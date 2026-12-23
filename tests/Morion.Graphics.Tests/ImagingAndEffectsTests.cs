using System.Buffers.Binary;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Effects;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Tests;

[TestClass]
public sealed class ImagingAndEffectsTests
{
    private sealed class LsbBitWriter
    {
        private readonly List<byte> _bytes = [];
        private int _current;
        private int _bitCount;

        public void WriteBits(int value, int count)
        {
            for (int i = 0; i < count; i++)
            {
                _current |= ((value >> i) & 1) << _bitCount;
                _bitCount++;
                if (_bitCount == 8)
                {
                    _bytes.Add((byte)_current);
                    _current = 0;
                    _bitCount = 0;
                }
            }
        }

        public byte[] ToArray()
        {
            if (_bitCount > 0)
            {
                _bytes.Add((byte)_current);
                _current = 0;
                _bitCount = 0;
            }
            return _bytes.ToArray();
        }
    }

    private static RgbaImage CreateSampleRgbaImage(int width = 8, int height = 8)
    {
        byte[] rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int pi = ((y * width) + x) * 4;
                rgba[pi] = (byte)(40 + x * 24);
                rgba[pi + 1] = (byte)(80 + y * 16);
                rgba[pi + 2] = 200;
                rgba[pi + 3] = 255;
            }
        }
        return new RgbaImage(width, height, rgba, hasNonOpaqueAlpha: false);
    }

    private static byte[] CreateMinimalBmp2x2()
    {
        byte[] bmp = new byte[70];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2, 4), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10, 4), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18, 4), 2);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22, 4), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(28, 2), 24);

        // Bottom row (y=1 in top-down) + Top row (y=0 in top-down), BGR order
        bmp[54] = 255; bmp[55] = 0; bmp[56] = 0;     // Blue
        bmp[57] = 0; bmp[58] = 255; bmp[59] = 0;     // Green
        bmp[62] = 0; bmp[63] = 0; bmp[64] = 255;     // Red
        bmp[65] = 255; bmp[66] = 255; bmp[67] = 255; // White
        return bmp;
    }

    private static byte[] CreateMinimalGif2x2()
    {
        var bw = new LsbBitWriter();
        bw.WriteBits(4, 3); // Clear
        bw.WriteBits(0, 3); // idx 0
        bw.WriteBits(1, 3); // idx 1
        bw.WriteBits(1, 3); // idx 1 (table size -> 8, codeBits -> 4)
        bw.WriteBits(0, 4); // idx 0
        bw.WriteBits(5, 4); // EOI
        byte[] lzw = bw.ToArray();

        var ms = new MemoryStream();
        ms.Write("GIF87a"u8);
        ms.Write([0x02, 0x00, 0x02, 0x00, 0x80, 0x00, 0x00]); // 2x2, GCT 2 entries
        ms.Write([255, 0, 0, 0, 0, 255]);                     // Red, Blue
        ms.Write([0x2C, 0x00, 0x00, 0x00, 0x00, 0x02, 0x00, 0x02, 0x00, 0x00]);
        ms.WriteByte(2);                                      // LZW min code size
        ms.WriteByte((byte)lzw.Length);
        ms.Write(lzw);
        ms.WriteByte(0x00);                                   // Sub-block terminator
        ms.WriteByte(0x3B);                                   // Trailer
        return ms.ToArray();
    }

    private static byte[] CreateMinimalVp8LWebP2x2()
    {
        var bw = new LsbBitWriter();
        bw.WriteBits(1, 14);  // width - 1
        bw.WriteBits(1, 14);  // height - 1
        bw.WriteBits(1, 1);   // alphaUsed
        bw.WriteBits(0, 3);   // version
        bw.WriteBits(0, 1);   // no transform
        bw.WriteBits(0, 1);   // no color cache
        bw.WriteBits(0, 1);   // no meta huffman

        ReadOnlySpan<int> singleSymbols = [128, 40, 220, 200, 0]; // G, R, B, A, Dist
        foreach (int sym in singleSymbols)
        {
            bw.WriteBits(1, 1);   // simple code
            bw.WriteBits(0, 1);   // numSymbols - 1 = 0 (1 symbol)
            bw.WriteBits(1, 1);   // 8-bit symbol
            bw.WriteBits(sym, 8);
        }

        byte[] bitData = bw.ToArray();
        byte[] vp8l = new byte[1 + bitData.Length];
        vp8l[0] = 0x2F;
        bitData.CopyTo(vp8l, 1);

        int pad = vp8l.Length & 1;
        int riffPayloadSize = 4 + 8 + vp8l.Length + pad;
        byte[] webp = new byte[8 + riffPayloadSize];
        "RIFF"u8.CopyTo(webp.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(webp.AsSpan(4, 4), (uint)riffPayloadSize);
        "WEBP"u8.CopyTo(webp.AsSpan(8, 4));
        "VP8L"u8.CopyTo(webp.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(webp.AsSpan(16, 4), (uint)vp8l.Length);
        vp8l.CopyTo(webp, 20);
        return webp;
    }

    /// <summary>
    /// 測試 ImageCodec 偵測與往返解碼 PNG 位元組時應正確還原尺寸與像素內容
    /// </summary>
    [TestMethod]
    public void Given_ValidPngBytes_When_DetectAndTryDecode_Then_ReturnsPngFormatAndPixels()
    {
        // Arrange
        RgbaImage src = CreateSampleRgbaImage(6, 4);
        byte[] png = ImageCodec.EncodePng(src.Pixels, src.Width, src.Height);

        // Act
        ImageFormat fmt = ImageCodec.DetectFormat(png);
        bool ok = ImageCodec.TryDecode(png, out RgbaImage? decoded, out string? error);

        // Assert
        Assert.AreEqual(ImageFormat.Png, fmt);
        Assert.IsTrue(ok, error);
        Assert.IsNotNull(decoded);
        CollectionAssert.AreEqual(src.RgbaPixels, decoded.RgbaPixels);
    }

    /// <summary>
    /// 測試 ImageCodec 偵測與解碼 JPEG 位元組時應正確辨識格式並還原目標解析度
    /// </summary>
    [TestMethod]
    public void Given_ValidJpegBytes_When_DetectAndTryDecode_Then_ReturnsJpegFormatAndDimensions()
    {
        // Arrange
        RgbaImage src = CreateSampleRgbaImage(8, 8);
        byte[] jpg = ImageCodec.EncodeJpeg(src.Pixels, src.Width, src.Height, 92);

        // Act
        ImageFormat fmt = ImageCodec.DetectFormat(jpg);
        bool ok = ImageCodec.TryDecode(jpg, out RgbaImage? decoded, out string? error);

        // Assert
        Assert.AreEqual(ImageFormat.Jpeg, fmt);
        Assert.IsTrue(ok, error);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(8, decoded.Width);
        Assert.AreEqual(8, decoded.Height);
    }

    /// <summary>
    /// 測試 ImageCodec 偵測與解碼 24-bit BI_RGB BMP 時應正確轉換 BGR 至上而下 RGBA 像素
    /// </summary>
    [TestMethod]
    public void Given_ValidBmpBytes_When_DetectAndTryDecode_Then_ReturnsBmpFormatAndTopDownRgba()
    {
        // Arrange
        byte[] bmp = CreateMinimalBmp2x2();

        // Act
        ImageFormat fmt = ImageCodec.DetectFormat(bmp);
        bool ok = ImageCodec.TryDecode(bmp, out RgbaImage? decoded, out string? error);

        // Assert
        Assert.AreEqual(ImageFormat.Bmp, fmt);
        Assert.IsTrue(ok, error);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(255, decoded.RgbaPixels[0]);
        Assert.AreEqual(0, decoded.RgbaPixels[1]);
    }

    /// <summary>
    /// 測試 ImageCodec 偵測與解碼 GIF87a LZW 位元串流時應正確透過調色盤還原 2x2 像素
    /// </summary>
    [TestMethod]
    public void Given_ValidGif87aBytes_When_DetectAndTryDecode_Then_ReturnsGifFormatAndPalettePixels()
    {
        // Arrange
        byte[] gif = CreateMinimalGif2x2();

        // Act
        ImageFormat fmt = ImageCodec.DetectFormat(gif);
        bool ok = ImageCodec.TryDecode(gif, out RgbaImage? decoded, out string? error);

        // Assert
        Assert.AreEqual(ImageFormat.Gif, fmt);
        Assert.IsTrue(ok, error);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(2, decoded.Width);
        Assert.AreEqual(255, decoded.RgbaPixels[0]);
        Assert.AreEqual(255, decoded.RgbaPixels[6]);
    }

    /// <summary>
    /// 測試 ImageCodec 偵測與解碼 WebP VP8L 無失真位元串流時應正確還原 ARGB 通道
    /// </summary>
    [TestMethod]
    public void Given_ValidWebPVp8LBytes_When_DetectAndTryDecode_Then_ReturnsWebPFormatAndAlphaPixels()
    {
        // Arrange
        byte[] webp = CreateMinimalVp8LWebP2x2();

        // Act
        ImageFormat fmt = ImageCodec.DetectFormat(webp);
        bool ok = ImageCodec.TryDecode(webp, out RgbaImage? decoded, out string? error);

        // Assert
        Assert.AreEqual(ImageFormat.WebP, fmt);
        Assert.IsTrue(ok, error);
        Assert.IsNotNull(decoded);
        Assert.AreEqual(200, decoded.RgbaPixels[3]);
        Assert.AreEqual(40, decoded.RgbaPixels[0]);
        Assert.AreEqual(128, decoded.RgbaPixels[1]);
        Assert.AreEqual(220, decoded.RgbaPixels[2]);
        Assert.AreEqual(200, decoded.RgbaPixels[3]);
    }

    /// <summary>
    /// 測試 ImageCodec 與 SvgInspector 處理有效 SVG XML 時應辨識為 SVG 並擷取尺寸與 viewBox，且不進行點陣解碼
    /// </summary>
    [TestMethod]
    public void Given_ValidSvgDocument_When_InspectingAndTryDecode_Then_ExtractsSvgMetadataAndSkipsRasterDecode()
    {
        // Arrange
        byte[] svg = Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"120\" height=\"80\" viewBox=\"0 0 120 80\"><rect width=\"120\" height=\"80\"/></svg>");

        // Act
        ImageFormat fmt = ImageCodec.DetectFormat(svg);
        bool inspected = SvgInspector.TryInspect(svg, out ImageInfo info);
        bool decoded = ImageCodec.TryDecode(svg, out _, out string? error);

        // Assert
        Assert.AreEqual(ImageFormat.Svg, fmt);
        Assert.IsTrue(inspected);
        Assert.AreEqual(120, info.Width);
        Assert.IsFalse(decoded);
        Assert.IsFalse(string.IsNullOrEmpty(error));
    }

    /// <summary>
    /// 測試 SvgInspector 遇到包含 DTD 實體定義之 XXE 風險文件時應安全拒絕解析
    /// </summary>
    [TestMethod]
    public void Given_SvgWithDoctypeEntity_When_TryParseMetadata_Then_RejectsUnsafeDtd()
    {
        // Arrange
        byte[] xxeSvg = Encoding.UTF8.GetBytes("<!DOCTYPE svg [<!ENTITY xxe SYSTEM \"file:///etc/passwd\">]><svg>&xxe;</svg>");

        // Act
        bool parsed = SvgInspector.TryParseMetadata(xxeSvg, out _);

        // Assert
        Assert.IsFalse(parsed);
    }

    /// <summary>
    /// 測試 ImageCodec 遇到未知無效位元組時應判定為 Unknown 並回傳失敗訊息
    /// </summary>
    [TestMethod]
    public void Given_UnrecognizedBytes_When_DetectAndTryDecode_Then_ReturnsUnknownAndError()
    {
        // Arrange
        byte[] garbage = [0x01, 0x02, 0x03, 0x04, 0x05];

        // Act
        ImageFormat fmt = ImageCodec.DetectFormat(garbage);
        bool ok = ImageCodec.TryDecode(garbage, out RgbaImage? image, out string? error);

        // Assert
        Assert.AreEqual(ImageFormat.Unknown, fmt);
        Assert.IsFalse(ok);
        Assert.IsNull(image);
        Assert.IsTrue(error!.Contains("IMAGE_DECODE_FAILED", StringComparison.Ordinal));
    }

    /// <summary>
    /// 測試 ImageResizer.ResizeBilinear 縮放半透明影像時應輸出目標解析度並保留 Alpha 通道狀態
    /// </summary>
    [TestMethod]
    public void Given_TranslucentImage_When_ResizeBilinear_Then_ProducesTargetDimensionsAndPreservesAlpha()
    {
        // Arrange
        byte[] pixels = [255, 0, 0, 128, 0, 255, 0, 200, 0, 0, 255, 100, 255, 255, 255, 255];
        var src = new RgbaImage(2, 2, pixels, hasNonOpaqueAlpha: true);

        // Act
        RgbaImage resized = ImageResizer.ResizeBilinear(src, 4, 4);

        // Assert
        Assert.AreEqual(4, resized.Width);
        Assert.AreEqual(4, resized.Height);
        Assert.IsTrue(resized.HasNonOpaqueAlpha);
    }

    /// <summary>
    /// 測試 ImageResizer.ResizeBilinear 傳入小於等於零的目標寬度時應拋出 ArgumentOutOfRangeException
    /// </summary>
    [TestMethod]
    public void Given_NonPositiveTargetWidth_When_ResizeBilinear_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        RgbaImage src = CreateSampleRgbaImage(4, 4);

        // Act
        Action act = () => ImageResizer.ResizeBilinear(src, 0, 4);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>
    /// 測試 ImageEffectProcessor 套用 None 色調預設值時應維持原圖像素不變
    /// </summary>
    [TestMethod]
    public void Given_ColorToneNone_When_ApplyEffect_Then_PreservesOriginalPixels()
    {
        // Arrange
        RgbaImage src = CreateSampleRgbaImage();
        var options = new ImageEffectOptions { ColorTonePreset = ImageColorTonePreset.None };

        // Act
        RgbaImage result = ImageEffectProcessor.Apply(src, options);

        // Assert
        CollectionAssert.AreEqual(src.RgbaPixels, result.RgbaPixels);
    }

    /// <summary>
    /// 測試 ImageEffectProcessor 套用 Grayscale 色調預設值時應產生等值 RGB 灰階像素
    /// </summary>
    [TestMethod]
    public void Given_ColorToneGrayscale_When_ApplyEffect_Then_ProducesEqualRgbChannels()
    {
        // Arrange
        RgbaImage src = CreateSampleRgbaImage();
        var options = new ImageEffectOptions { ColorTonePreset = ImageColorTonePreset.Grayscale };

        // Act
        RgbaImage result = ImageEffectProcessor.Apply(src, options);

        // Assert
        Assert.AreEqual(result.RgbaPixels[0], result.RgbaPixels[1]);
        Assert.AreEqual(result.RgbaPixels[1], result.RgbaPixels[2]);
    }

    /// <summary>
    /// 測試 ImageEffectProcessor 套用 Sepia 色調預設值時應偏移為暖色棕褐色階 (R >= B)
    /// </summary>
    [TestMethod]
    public void Given_ColorToneSepia_When_ApplyEffect_Then_ShiftsTowardWarmSepia()
    {
        // Arrange
        RgbaImage src = CreateSampleRgbaImage();
        var options = new ImageEffectOptions { ColorTonePreset = ImageColorTonePreset.Sepia };

        // Act
        RgbaImage result = ImageEffectProcessor.Apply(src, options);

        // Assert
        Assert.IsTrue(result.RgbaPixels[0] >= result.RgbaPixels[2]);
    }

    /// <summary>
    /// 測試 ImageEffectProcessor 套用 Invert 色調預設值時應精準反轉 RGB 色彩且保留 Alpha
    /// </summary>
    [TestMethod]
    public void Given_ColorToneInvert_When_ApplyEffect_Then_InvertsRgbAndPreservesAlpha()
    {
        // Arrange
        RgbaImage src = CreateSampleRgbaImage();
        var options = new ImageEffectOptions { ColorTonePreset = ImageColorTonePreset.Invert };

        // Act
        RgbaImage result = ImageEffectProcessor.Apply(src, options);

        // Assert
        Assert.AreEqual((byte)(255 - src.RgbaPixels[0]), result.RgbaPixels[0]);
        Assert.AreEqual((byte)(255 - src.RgbaPixels[1]), result.RgbaPixels[1]);
        Assert.AreEqual((byte)(255 - src.RgbaPixels[2]), result.RgbaPixels[2]);
        Assert.AreEqual(src.RgbaPixels[3], result.RgbaPixels[3]);
    }

    /// <summary>
    /// 測試 ImageEffectProcessor 套用 Warm 色調預設值時應增加暖紅色能量且壓低冷藍色
    /// </summary>
    [TestMethod]
    public void Given_ColorToneWarm_When_ApplyEffect_Then_BoostsRedChannel()
    {
        // Arrange
        RgbaImage src = CreateSampleRgbaImage();
        var options = new ImageEffectOptions { ColorTonePreset = ImageColorTonePreset.Warm };

        // Act
        RgbaImage result = ImageEffectProcessor.Apply(src, options);

        // Assert
        Assert.IsTrue(result.RgbaPixels[0] > src.RgbaPixels[0]);
    }

    /// <summary>
    /// 測試 ImageEffectProcessor 套用 Cool 色調預設值時應提升冷藍色相對於紅色的比例
    /// </summary>
    [TestMethod]
    public void Given_ColorToneCool_When_ApplyEffect_Then_BoostsBlueRelativeToRed()
    {
        // Arrange
        RgbaImage src = CreateSampleRgbaImage();
        var options = new ImageEffectOptions { ColorTonePreset = ImageColorTonePreset.Cool };

        // Act
        RgbaImage result = ImageEffectProcessor.Apply(src, options);

        // Assert
        Assert.IsTrue(result.RgbaPixels[2] >= src.RgbaPixels[2] && result.RgbaPixels[0] <= src.RgbaPixels[0]);
    }

    /// <summary>
    /// 測試 ImageEffectProcessor 套用 Washout 色調預設值時應提高整體明度產生高調淡化效果
    /// </summary>
    [TestMethod]
    public void Given_ColorToneWashout_When_ApplyEffect_Then_LightensDarkPixels()
    {
        // Arrange
        RgbaImage src = CreateSampleRgbaImage();
        var options = new ImageEffectOptions { ColorTonePreset = ImageColorTonePreset.Washout };

        // Act
        RgbaImage result = ImageEffectProcessor.Apply(src, options);

        // Assert
        Assert.IsTrue(result.RgbaPixels[0] > src.RgbaPixels[0]);
    }

    /// <summary>
    /// 測試 ImageEffectProcessor 套用 Linear 雙色漸層疊加時應改變影像色調分布
    /// </summary>
    [TestMethod]
    public void Given_LinearGradientOverlay_When_ApplyEffect_Then_ModifiesPixelColors()
    {
        // Arrange
        RgbaImage src = CreateSampleRgbaImage();
        var options = new ImageEffectOptions
        {
            GradientOverlayStyle = ImageGradientOverlayStyle.Linear,
            GradientStartColorHex = "#FF4040",
            GradientEndColorHex = "#2060FF",
            GradientOpacity = 0.65,
            GradientAngleDegrees = 45.0
        };

        // Act
        RgbaImage result = ImageEffectProcessor.Apply(src, options);

        // Assert
        Assert.IsFalse(src.RgbaPixels.AsSpan().SequenceEqual(result.RgbaPixels));
    }

    /// <summary>
    /// 測試 ImageEffectProcessor 套用 Radial 雙色漸層疊加時應產生與原圖不同之放射染色效果
    /// </summary>
    [TestMethod]
    public void Given_RadialGradientOverlay_When_ApplyEffect_Then_ModifiesPixelColors()
    {
        // Arrange
        RgbaImage src = CreateSampleRgbaImage();
        var options = new ImageEffectOptions
        {
            GradientOverlayStyle = ImageGradientOverlayStyle.Radial,
            GradientStartColorHex = "#FFF080",
            GradientEndColorHex = "#102040",
            GradientOpacity = 0.7
        };

        // Act
        RgbaImage result = ImageEffectProcessor.Apply(src, options);

        // Assert
        Assert.IsFalse(src.RgbaPixels.AsSpan().SequenceEqual(result.RgbaPixels));
    }

    /// <summary>
    /// 測試 ImageEffectProcessor 套用 DropShadow 與 OuterGlow 時應自動擴展畫布尺寸並含透明邊界
    /// </summary>
    [TestMethod]
    public void Given_DropShadowAndOuterGlow_When_ApplyEffect_Then_ExpandsCanvasDimensions()
    {
        // Arrange
        RgbaImage src = CreateSampleRgbaImage(16, 16);
        ImageEffectOptions options = ImageEffectOptions.FromPreset(ImageBlendPreset.RoundedCard);
        options.GlowColorHex = "#40A0FF";
        options.GlowRadiusPt = 3.0;

        // Act
        RgbaImage result = ImageEffectProcessor.Apply(src, options);

        // Assert
        Assert.IsTrue(result.Width > src.Width);
        Assert.IsTrue(result.Height > src.Height);
        Assert.IsTrue(result.HasNonOpaqueAlpha);
    }

    /// <summary>
    /// 測試 ImageEffectProcessor.ApplyToEncodedBytes 應將來源 PNG 套用 DeckledPaper 預設並重新編碼為有效 PNG
    /// </summary>
    [TestMethod]
    public void Given_EncodedPng_When_ApplyToEncodedBytes_Then_ReturnsProcessedPngBytes()
    {
        // Arrange
        RgbaImage src = CreateSampleRgbaImage(12, 12);
        byte[] srcPng = ImageCodec.EncodePng(src.Pixels, src.Width, src.Height);
        ImageEffectOptions options = ImageEffectOptions.FromPreset(ImageBlendPreset.DeckledPaper);

        // Act
        byte[] outPng = ImageEffectProcessor.ApplyToEncodedBytes(srcPng, options);

        // Assert
        Assert.AreEqual(ImageFormat.Png, ImageCodec.DetectFormat(outPng));
        Assert.IsTrue(ImageCodec.TryDecode(outPng, out RgbaImage? processed, out _));
        Assert.IsTrue(processed!.Width > src.Width);
    }

    /// <summary>
    /// 測試 ImageEffectProcessor.Apply 傳入 null 影像時應拋出 ArgumentNullException
    /// </summary>
    [TestMethod]
    public void Given_NullImage_When_ApplyEffect_Then_ThrowsArgumentNullException()
    {
        // Arrange
        var options = new ImageEffectOptions { Opacity = 0.8 };

        // Act
        Action act = () => ImageEffectProcessor.Apply(null!, options);

        // Assert
        Assert.ThrowsException<ArgumentNullException>(act);
    }

    /// <summary>
    /// 測試 ImageEffectProcessor.Apply 傳入不合法色碼選項時應拋出 ArgumentException
    /// </summary>
    [TestMethod]
    public void Given_InvalidTintHexOption_When_ApplyEffect_Then_ThrowsArgumentException()
    {
        // Arrange
        RgbaImage src = CreateSampleRgbaImage(4, 4);
        var invalidOptions = new ImageEffectOptions { TintColorHex = "NOT_HEX", TintStrength = 0.5 };

        // Act
        Action act = () => ImageEffectProcessor.Apply(src, invalidOptions);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }
}
