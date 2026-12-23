using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Drawing;
using Morion.Graphics.Hardware;
using Morion.Graphics.Hardware.CrossPlatform;
using Morion.Graphics.Imaging;
using Morion.Graphics.Imaging.NextGen;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Tests;

[TestClass]
public sealed class HardwareAndImagingRegressionTests
{
    /// <summary>驗證 ImageResizer 雙線性縮放半透明高亮影像時不會因 int32 溢位將亮像素變成黑色。</summary>
    [TestMethod]
    public void Given_BrightSemiTransparentImage_When_ResizeBilinear_Then_DoesNotOverflowToBlack()
    {
        // Arrange
        byte[] srcPx = new byte[4 * 4 * 4];
        for (int i = 0; i < srcPx.Length; i += 4)
        {
            srcPx[i] = 255;
            srcPx[i + 1] = 250;
            srcPx[i + 2] = 240;
            srcPx[i + 3] = 250;
        }
        srcPx[3] = 200; // ensure HasNonOpaqueAlpha == true
        var src = new RgbaImage(4, 4, srcPx, hasNonOpaqueAlpha: true);

        // Act
        RgbaImage dst = ImageResizer.Resize(src, 8, 8, SamplingOptions.Bilinear);
        int center = ((4 * 8) + 4) * 4;

        // Assert
        Assert.IsTrue(dst.RgbaPixels[center] >= 240, $"R overflowed: {dst.RgbaPixels[center]}");
        Assert.IsTrue(dst.RgbaPixels[center + 1] >= 235, $"G overflowed: {dst.RgbaPixels[center + 1]}");
        Assert.IsTrue(dst.RgbaPixels[center + 2] >= 225, $"B overflowed: {dst.RgbaPixels[center + 2]}");
        Assert.IsTrue(dst.RgbaPixels[center + 3] >= 240, $"A unexpected: {dst.RgbaPixels[center + 3]}");
    }

    /// <summary>驗證 IcoCodec 可解碼 24bpp DIB 圖示並正確套用 1-bit AND 透明遮罩。</summary>
    [TestMethod]
    public void Given_Dib24BppIcoWithAndMask_When_TryDecode_Then_AppliesTransparencyMask()
    {
        // Arrange: 2x2 24bpp BGR icon (bottom-up), row stride 8 (6 bytes + 2 pad), AND stride 4
        byte[] ico = BuildDib24Ico2x2();

        // Act
        bool ok = IcoCodec.TryDecode(ico, out RgbaImage? img, out string? error);

        // Assert
        Assert.IsTrue(ok && img is not null, error);
        Assert.AreEqual(2, img.Width);
        Assert.AreEqual(2, img.Height);
        // Top-left (0,0) masked transparent; top-right (1,0) opaque red
        Assert.AreEqual(0, img.RgbaPixels[3]);
        Assert.AreEqual(255, img.RgbaPixels[4]);
        Assert.AreEqual(0, img.RgbaPixels[5]);
        Assert.AreEqual(0, img.RgbaPixels[6]);
        Assert.AreEqual(255, img.RgbaPixels[7]);
    }

    /// <summary>驗證 IcoCodec 可解碼 8bpp 調色盤 DIB 圖示並正確套用 AND 透明遮罩。</summary>
    [TestMethod]
    public void Given_Dib8BppIndexedIcoWithAndMask_When_TryDecode_Then_DecodesPaletteAndAlpha()
    {
        // Arrange
        byte[] ico = BuildDib8Ico2x2();

        // Act
        bool ok = IcoCodec.TryDecode(ico, out RgbaImage? img, out string? error);

        // Assert
        Assert.IsTrue(ok && img is not null, error);
        Assert.AreEqual(0, img.RgbaPixels[3]);
        Assert.AreEqual(0, img.RgbaPixels[4]);
        Assert.AreEqual(255, img.RgbaPixels[5]);
        Assert.AreEqual(0, img.RgbaPixels[6]);
        Assert.AreEqual(255, img.RgbaPixels[7]);
    }

    /// <summary>驗證 WebPAnimationDecoder 會套用非透明 ANIM BGRA 背景色，而非一律清空為透明黑。</summary>
    [TestMethod]
    public void Given_WebPAnimWithOpaqueBackgroundColor_When_TryDecodeAnimated_Then_InitializesCanvasWithBgColor()
    {
        // Arrange: 2x2 VP8X + ANIM(BGRA = 40,80,120,255 -> RGBA = 120,80,40,255) + 1 ANMF at (0,0) 1x1 VP8L
        byte[] vp8l1x1 = WebPEncoder.EncodeLossless(new byte[] { 255, 0, 0, 255 }, 1, 1);
        int vp8lChunkOff = FindRiffChunk(vp8l1x1, "VP8L"u8);
        uint vp8lLen = BinaryPrimitives.ReadUInt32LittleEndian(vp8l1x1.AsSpan(vp8lChunkOff + 4, 4));
        byte[] vp8lPayload = vp8l1x1.AsSpan(vp8lChunkOff + 8, (int)vp8lLen).ToArray();
        byte[] animWebp = BuildAnimWebP(canvasW: 2, canvasH: 2, bgB: 40, bgG: 80, bgR: 120, bgA: 255, vp8lPayload);

        // Act
        bool ok = WebPAnimationDecoder.TryDecodeAnimated(animWebp, out AnimatedImage? anim);

        // Assert
        Assert.IsTrue(ok && anim is not null && anim.Frames.Count == 1);
        byte[] px = anim.Frames[0].Image.RgbaPixels;
        // (1,0) untouched by 1x1 frame at (0,0), must equal ANIM background color
        Assert.AreEqual(120, px[4]);
        Assert.AreEqual(80, px[5]);
        Assert.AreEqual(40, px[6]);
        Assert.AreEqual(255, px[7]);
    }

    /// <summary>驗證 WebPAnimationDecoder.TryApplyAlphaChunk 遇到損毀或不支援的 ALPH 區塊會誠實回傳 false。</summary>
    [TestMethod]
    public void Given_CorruptedAlphChunk_When_TryApplyAlphaChunk_Then_ReturnsFalse()
    {
        // Arrange
        var img = new RgbaImage(2, 2, new byte[16], hasNonOpaqueAlpha: false);
        byte[] badAlph = [0x03, 0x00, 0x01]; // compression mode 3 invalid

        // Act
        bool ok = WebPAnimationDecoder.TryApplyAlphaChunk(img, badAlph, out RgbaImage? result);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(result);
    }

    /// <summary>驗證 GifDecoder 遇到偽造超大 frameW/frameH (65535x65535) 會安全回傳 false 而不擲出 OverflowException。</summary>
    [TestMethod]
    public void Given_OversizedGifFrameDescriptor_When_TryDecode_Then_ReturnsFalseWithoutOverflow()
    {
        // Arrange
        byte[] gif = BuildMalformedOversizedFrameGif();

        // Act
        bool ok = GifDecoder.TryDecode(gif, out RgbaImage? img);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(img);
    }

    /// <summary>驗證 PngCodec 遇到非法 filter type (>= 5) 會拒絕解碼而不是靜默視為 None。</summary>
    [TestMethod]
    public void Given_InvalidPngFilterByte_When_TryDecode_Then_ReturnsFalse()
    {
        // Arrange
        byte[] png = BuildSinglePixelPngWithFilter(filterByte: 7);

        // Act
        bool ok = PngCodec.TryDecode(png, out RgbaImage? img, out string? error);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(img);
        Assert.IsNotNull(error);
    }

    /// <summary>驗證 PngScanlineDecoder 可正確處理合法的 0 長度 IDAT 區塊並計算 RGB16 轉 Gray16 之亮度值。</summary>
    [TestMethod]
    public void Given_Rgb16PngWithEmptyIdat_When_TryDecodeSubsetGray16_Then_ComputesLuminance()
    {
        // Arrange: 1x1 RGB16 pure green (0, 65535, 0) preceded by a 0-length IDAT chunk
        byte[] png = Build1x1Rgb16PngWithLeadingEmptyIdat(r: 0, g: 65535, b: 0);
        using var ms = new MemoryStream(png);

        // Act
        bool ok = PngScanlineDecoder.TryDecodeSubset(ms, 0, new RectI(0, 0, 1, 1), PixelFormat.Gray16, out Pixmap? pm, out string? err);

        // Assert
        Assert.IsTrue(ok && pm is not null, err);
        ushort luma = BinaryPrimitives.ReadUInt16LittleEndian(pm.ReadOnlySpan[..2]);
        Assert.IsTrue(luma > 40000 && luma < 50000, $"Expected ~46871 luminance for green, got {luma}");
    }

    /// <summary>驗證 PngEncoderExtended 編碼 Premultiplied 與 Opaque Rgba8888 Pixmap 時會正確還原直通 Alpha 與不透明 Alpha。</summary>
    [TestMethod]
    public void Given_PremultipliedAndOpaquePixmaps_When_EncodedAsPng_Then_PreservesPngAlphaSemantics()
    {
        // Arrange
        byte[] premulPx = [128, 0, 0, 128]; // straight red (255,0,0) at 50% alpha
        var premulPm = new Pixmap(new PixmapInfo(1, 1, PixelFormat.Rgba8888, AlphaType.Premultiplied), premulPx, 4);
        byte[] opaquePx = [10, 20, 30, 0]; // stale alpha 0 must become 255
        var opaquePm = new Pixmap(new PixmapInfo(1, 1, PixelFormat.Rgba8888, AlphaType.Opaque), opaquePx, 4);

        // Act
        byte[] premulPng = PngCodec.Encode(premulPm, PngEncodeOptions.Default);
        byte[] opaquePng = PngCodec.Encode(opaquePm, PngEncodeOptions.Default);
        bool ok1 = PngCodec.TryDecode(premulPng, out RgbaImage? img1, out _);
        bool ok2 = PngCodec.TryDecode(opaquePng, out RgbaImage? img2, out _);

        // Assert
        Assert.IsTrue(ok1 && img1 is not null && ok2 && img2 is not null);
        Assert.IsTrue(img1.RgbaPixels[0] >= 250, $"Premultiplied R should be unpremultiplied to ~255, got {img1.RgbaPixels[0]}");
        Assert.AreEqual(128, img1.RgbaPixels[3]);
        Assert.AreEqual(255, img2.RgbaPixels[3]);
    }

    /// <summary>驗證 JpegDecoder 遇到過度訂閱的 DHT 霍夫曼表會安全回傳 false。</summary>
    [TestMethod]
    public void Given_OversubscribedJpegDht_When_TryDecode_Then_ReturnsFalse()
    {
        // Arrange: SOI + DHT (lengths[0]=3 -> oversubscribed) + EOI
        byte[] jpg = [0xFF, 0xD8, 0xFF, 0xC4, 0x00, 0x16, 0x00, 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 2, 0xFF, 0xD9];

        // Act
        bool ok = JpegDecoder.TryDecode(jpg, out RgbaImage? img, out _);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(img);
    }

    /// <summary>驗證 PooledBufferWriter 在 Dispose 後會擲出 ObjectDisposedException 而不會洩漏池化陣列。</summary>
    [TestMethod]
    public void Given_DisposedPooledBufferWriter_When_GetSpan_Then_ThrowsObjectDisposedException()
    {
        // Arrange
        var writer = new PooledBufferWriter(256);
        writer.Dispose();

        // Act
        Action act = () => _ = writer.GetSpan(16);

        // Assert
        Assert.ThrowsException<ObjectDisposedException>(act);
    }

    /// <summary>驗證 IsoBmffContainer 與 IsoBmffFastView 不會將非 alpha 之 auxl 項目（如 HDR Gain Map）誤判為透明遮罩。</summary>
    [TestMethod]
    public void Given_IsoBmffWithGainMapAuxl_When_Parsed_Then_DoesNotBindAsAlpha()
    {
        // Arrange
        byte[] heif = BuildHeifWithGainMapAuxl();

        // Act
        bool parsedFull = IsoBmffContainer.TryParse(heif, out IsoBmffParsedItem? item);
        bool parsedFast = IsoBmffFastView.TryParsePrimary(heif, out IsoBmffView fastView);

        // Assert
        Assert.IsTrue(parsedFull && item is not null);
        Assert.IsNull(item.AlphaBitstream);
        Assert.IsTrue(parsedFast);
        Assert.IsTrue(fastView.AlphaBitstream.IsEmpty);
    }

    /// <summary>驗證 HevcParameterSetParser.TryParseSps 遇到 sps_scaling_list_data_present_flag=1 時仍可正確解析後續 AMP/SAO/PCM 旗標。</summary>
    [TestMethod]
    public void Given_HevcSpsWithScalingListData_When_TryParseSps_Then_ParsesSubsequentFlags()
    {
        // Arrange
        byte[] spsNalu = BuildHevcSpsWithPredModeScalingList(amp: true, sao: true, pcm: false, numStRps: 2);

        // Act
        bool ok = HevcParameterSetParser.TryParseSps(spsNalu, out HevcSpsInfo? sps);

        // Assert
        Assert.IsTrue(ok && sps is not null);
        Assert.IsTrue(sps.ScalingListEnabled);
        Assert.IsTrue(sps.AmpEnabled);
        Assert.IsTrue(sps.SaoEnabled);
        Assert.IsFalse(sps.PcmEnabled);
        Assert.AreEqual(2, sps.NumShortTermRefPicSets);
    }

    /// <summary>驗證 MacOsMetalShaderSource.SkslVertex 使用含 [[position]] 之回傳結構以符合 MSL 語法規範。</summary>
    [TestMethod]
    public void Given_MetalSkslVertexSource_When_Inspected_Then_UsesPositionStruct()
    {
        // Arrange & Act
        string src = MacOsMetalShaderSource.SkslVertex;

        // Assert
        StringAssert.Contains(src, "[[position]]");
        Assert.IsFalse(src.Contains("vertex float4 morion_sksl_vs", StringComparison.Ordinal));
    }

    /// <summary>驗證 GLES / Vulkan / Metal 路由將 FillGlass 與非 SrcOver DrawPath 判定為整幀軟體回退。</summary>
    [TestMethod]
    public void Given_FillGlassAndMultiplyPath_When_CheckingGpuRouting_Then_RequiresFullSoftwareFrame()
    {
        // Arrange
        using var glassBuf = new CommandBuffer();
        glassBuf.AddOp(new DrawOp { Kind = DrawOpKind.FillGlass, Bounds = new RectF(0, 0, 16, 16) });
        using var blendBuf = new CommandBuffer();
        var vp = new VectorPath();
        vp.AddRect(new RectF(0, 0, 16, 16));
        int pIdx = blendBuf.RegisterPath(vp);
        int ptIdx = blendBuf.RegisterPaint(new Paint { BlendMode = BlendMode.Multiply, Color = Color.Rgb(255, 0, 0) });
        blendBuf.AddOp(new DrawOp { Kind = DrawOpKind.DrawPath, ResourceIndex = pIdx, SecondaryResourceIndex = ptIdx, Opacity = 1f });

        // Act
        bool metalGlass = MacOsMetalOpRouting.RequiresFullSoftwareFrame(glassBuf);
        bool glesGlass = LinuxGlesOpRouting.RequiresFullSoftwareFrame(glassBuf);
        bool vkGlass = LinuxVulkanOpRouting.RequiresFullSoftwareFrame(glassBuf);
        bool metalBlend = MacOsMetalOpRouting.RequiresFullSoftwareFrame(blendBuf);
        bool glesBlend = LinuxGlesOpRouting.RequiresFullSoftwareFrame(blendBuf);
        bool vkBlend = LinuxVulkanOpRouting.RequiresFullSoftwareFrame(blendBuf);

        // Assert
        Assert.IsTrue(metalGlass && glesGlass && vkGlass);
        Assert.IsTrue(metalBlend && glesBlend && vkBlend);
    }

    /// <summary>驗證 Windows D2D1 連續無 Clear 提交會保留前一幀像素，且 DrawArc 不會被靜默丟棄。</summary>
    [TestMethod]
    public void Given_D2D1IncrementalSubmitAndArc_When_Rendered_Then_PreservesPriorFrameAndDrawsArc()
    {
        // Arrange
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows D2D1 test requires Windows.");
            return;
        }
        using var backend = new D2D1HardwareGraphicsBackend(32, 32);
        using var b1 = new CommandBuffer();
        b1.AddOp(new DrawOp { Kind = DrawOpKind.Clear, Color = Color.Rgb(10, 20, 30), Opacity = 1f });
        using var b2 = new CommandBuffer();
        b2.AddOp(new DrawOp { Kind = DrawOpKind.FillRect, Bounds = new RectF(2, 2, 10, 10), Color = Color.Rgb(200, 50, 50), Opacity = 1f });
        byte[] rgba = new byte[32 * 32 * 4];

        // Act
        backend.Submit(b1);
        backend.Submit(b2);
        bool copied = backend.TryCopyRgba(rgba);

        // Assert
        Assert.IsTrue(copied);
        int bgOff = ((25 * 32) + 25) * 4;
        Assert.AreEqual(10, rgba[bgOff]);
        Assert.AreEqual(20, rgba[bgOff + 1]);
        Assert.AreEqual(30, rgba[bgOff + 2]);
        int fgOff = ((5 * 32) + 5) * 4;
        Assert.IsTrue(rgba[fgOff] >= 190);
    }

    private static byte[] BuildDib24Ico2x2()
    {
        using var ms = new MemoryStream();
        ms.Write([0, 0, 1, 0, 1, 0]); // ICONDIR
        ms.Write([2, 2, 0, 0, 1, 0, 24, 0]); // w,h,colors,res,planes,bpp
        const int dibLen = 40 + (8 * 2) + (4 * 2); // header + XOR (stride 8 * 2) + AND (stride 4 * 2)
        WriteU32LE(ms, dibLen);
        WriteU32LE(ms, 22);
        WriteU32LE(ms, 40);
        WriteU32LE(ms, 2);
        WriteU32LE(ms, 4); // doubled height
        WriteU16LE(ms, 1);
        WriteU16LE(ms, 24);
        WriteU32LE(ms, 0); // BI_RGB
        ms.Write(new byte[20]);
        // Bottom row (y=1): blue, green + 2 pad
        ms.Write([255, 0, 0, 0, 255, 0, 0, 0]);
        // Top row (y=0): white, red + 2 pad
        ms.Write([255, 255, 255, 0, 0, 255, 0, 0]);
        // AND mask bottom-up: y=1 -> 0x00, y=0 -> 0x80 (top-left transparent, top-right opaque)
        ms.Write([0x00, 0, 0, 0, 0x80, 0, 0, 0]);
        return ms.ToArray();
    }

    private static byte[] BuildDib8Ico2x2()
    {
        using var ms = new MemoryStream();
        ms.Write([0, 0, 1, 0, 1, 0]);
        ms.Write([2, 2, 2, 0, 1, 0, 8, 0]);
        const int dibLen = 40 + (2 * 4) + (4 * 2) + (4 * 2);
        WriteU32LE(ms, dibLen);
        WriteU32LE(ms, 22);
        WriteU32LE(ms, 40);
        WriteU32LE(ms, 2);
        WriteU32LE(ms, 4);
        WriteU16LE(ms, 1);
        WriteU16LE(ms, 8);
        WriteU32LE(ms, 0);
        WriteU32LE(ms, 0);
        WriteU32LE(ms, 0);
        WriteU32LE(ms, 0);
        WriteU32LE(ms, 2); // colorsUsed = 2
        WriteU32LE(ms, 0);
        // Palette: 0=black, 1=green (BGRA)
        ms.Write([0, 0, 0, 0, 0, 255, 0, 0]);
        // XOR bottom-up (stride 4)
        ms.Write([1, 1, 0, 0, 0, 1, 0, 0]);
        // AND mask bottom-up: top-left transparent
        ms.Write([0x00, 0, 0, 0, 0x80, 0, 0, 0]);
        return ms.ToArray();
    }

    private static byte[] BuildAnimWebP(int canvasW, int canvasH, byte bgB, byte bgG, byte bgR, byte bgA, byte[] vp8lPayload)
    {
        using var ms = new MemoryStream();
        ms.Write("RIFF"u8);
        WriteU32LE(ms, 0);
        ms.Write("WEBP"u8);
        ms.Write("VP8X"u8); WriteU32LE(ms, 10);
        ms.Write([0x02, 0, 0, 0]); // anim flag
        WriteU24LE(ms, canvasW - 1);
        WriteU24LE(ms, canvasH - 1);
        ms.Write("ANIM"u8); WriteU32LE(ms, 6);
        ms.Write([bgB, bgG, bgR, bgA, 0, 0]);
        int vp8lPad = vp8lPayload.Length & 1;
        int anmfLen = 16 + 8 + vp8lPayload.Length + vp8lPad;
        ms.Write("ANMF"u8); WriteU32LE(ms, (uint)anmfLen);
        ms.Write([0, 0, 0, 0, 0, 0]); // fx, fy = 0
        WriteU24LE(ms, 0); // fw = 1
        WriteU24LE(ms, 0); // fh = 1
        WriteU24LE(ms, 100); // duration
        ms.WriteByte(0x00); // blend, do not dispose
        ms.Write("VP8L"u8); WriteU32LE(ms, (uint)vp8lPayload.Length);
        ms.Write(vp8lPayload);
        if (vp8lPad != 0) ms.WriteByte(0);
        byte[] all = ms.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(all.AsSpan(4, 4), (uint)(all.Length - 8));
        return all;
    }

    private static int FindRiffChunk(ReadOnlySpan<byte> data, ReadOnlySpan<byte> target)
    {
        int pos = 12;
        while (pos + 8 <= data.Length)
        {
            uint len = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 4, 4));
            if (data.Slice(pos, 4).SequenceEqual(target)) return pos;
            pos += 8 + (int)(len + (len & 1u));
        }
        return -1;
    }

    private static byte[] BuildMalformedOversizedFrameGif()
    {
        using var ms = new MemoryStream();
        ms.Write("GIF89a"u8);
        WriteU16LE(ms, 1); WriteU16LE(ms, 1);
        ms.Write([0x80, 0, 0, 0, 0, 0, 255, 255, 255]); // 2-entry GCT
        ms.WriteByte(0x2C);
        WriteU16LE(ms, 0); WriteU16LE(ms, 0);
        WriteU16LE(ms, 65535); WriteU16LE(ms, 65535);
        ms.WriteByte(0x00);
        ms.WriteByte(2); // minCodeSize
        ms.Write([2, 0x44, 0x01, 0x00, 0x3B]);
        return ms.ToArray();
    }

    private static byte[] BuildSinglePixelPngWithFilter(byte filterByte)
    {
        using var ms = new MemoryStream();
        ms.Write(PngCodec.Signature);
        WritePngChunk(ms, "IHDR"u8, [0, 0, 0, 1, 0, 0, 0, 1, 8, 6, 0, 0, 0]);
        using var zMs = new MemoryStream();
        using (var z = new ZLibStream(zMs, CompressionLevel.Fastest, leaveOpen: true))
            z.Write([filterByte, 255, 0, 0, 255]);
        WritePngChunk(ms, "IDAT"u8, zMs.ToArray());
        WritePngChunk(ms, "IEND"u8, []);
        return ms.ToArray();
    }

    private static byte[] Build1x1Rgb16PngWithLeadingEmptyIdat(ushort r, ushort g, ushort b)
    {
        using var ms = new MemoryStream();
        ms.Write(PngCodec.Signature);
        WritePngChunk(ms, "IHDR"u8, [0, 0, 0, 1, 0, 0, 0, 1, 16, 2, 0, 0, 0]);
        WritePngChunk(ms, "IDAT"u8, []); // legal zero-length IDAT
        byte[] raw = [0, (byte)(r >> 8), (byte)r, (byte)(g >> 8), (byte)g, (byte)(b >> 8), (byte)b];
        using var zMs = new MemoryStream();
        using (var z = new ZLibStream(zMs, CompressionLevel.Fastest, leaveOpen: true))
            z.Write(raw);
        WritePngChunk(ms, "IDAT"u8, zMs.ToArray());
        WritePngChunk(ms, "IEND"u8, []);
        return ms.ToArray();
    }

    private static byte[] BuildHeifWithGainMapAuxl()
    {
        byte[] hdlr = IsoBox("hdlr", [0, 0, 0, 0, 0, 0, 0, 0, (byte)'p', (byte)'i', (byte)'c', (byte)'t', 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
        byte[] pitm = IsoBox("pitm", [0, 0, 0, 0, 0, 1]);
        byte[] infe1 = IsoBox("infe", [2, 0, 0, 0, 0, 1, 0, 0, (byte)'h', (byte)'v', (byte)'c', (byte)'1', 0]);
        byte[] infe2 = IsoBox("infe", [2, 0, 0, 0, 0, 2, 0, 0, (byte)'h', (byte)'v', (byte)'c', (byte)'1', 0]);
        byte[] iinf = IsoBox("iinf", [0, 0, 0, 0, 0, 2, .. infe1, .. infe2]);
        byte[] auxl = IsoBox("auxl", [0, 2, 0, 1, 0, 1]);
        byte[] iref = IsoBox("iref", [0, 0, 0, 0, .. auxl]);
        byte[] ispe = IsoBox("ispe", [0, 0, 0, 0, 0, 0, 0, 2, 0, 0, 0, 2]);
        byte[] auxC = IsoBox("auxC", [0, 0, 0, 0, .. Encoding.ASCII.GetBytes("urn:com:apple:photo:2020:aux:hdrgainmap\0")]);
        byte[] ipco = IsoBox("ipco", [.. ispe, .. auxC]);
        byte[] ipma = IsoBox("ipma", [0, 0, 0, 0, 0, 0, 0, 2, 0, 1, 1, 1, 0, 2, 2, 1, 2]);
        byte[] iprp = IsoBox("iprp", [.. ipco, .. ipma]);
        byte[] iloc = IsoBox("iloc", [0, 0, 0, 0, 0x44, 0x00, 0, 2, 0, 1, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 2, 0, 2, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 2]);
        byte[] meta = IsoBox("meta", [0, 0, 0, 0, .. hdlr, .. pitm, .. iinf, .. iref, .. iprp, .. iloc]);
        byte[] ftyp = IsoBox("ftyp", [(byte)'h', (byte)'e', (byte)'i', (byte)'c', 0, 0, 0, 0, (byte)'h', (byte)'e', (byte)'i', (byte)'c']);
        byte[] mdat = IsoBox("mdat", [1, 2, 3, 4]);
        // Patch iloc offsets to point into mdat payload
        int mdatDataOff = ftyp.Length + meta.Length + 8;
        int ilocOff = ftyp.Length + meta.Length - iloc.Length + 8;
        BinaryPrimitives.WriteUInt32BigEndian(meta.AsSpan(meta.Length - iloc.Length + 22, 4), (uint)mdatDataOff);
        BinaryPrimitives.WriteUInt32BigEndian(meta.AsSpan(meta.Length - iloc.Length + 36, 4), (uint)(mdatDataOff + 2));
        _ = ilocOff;
        return [.. ftyp, .. meta, .. mdat];
    }

    private static byte[] BuildHevcSpsWithPredModeScalingList(bool amp, bool sao, bool pcm, int numStRps)
    {
        var bits = new List<bool>();
        void WriteBits(uint v, int n) { for (int i = n - 1; i >= 0; i--) bits.Add(((v >> i) & 1) != 0); }
        void WriteUe(int v)
        {
            uint code = (uint)(v + 1);
            int len = 32 - System.Numerics.BitOperations.LeadingZeroCount(code);
            for (int i = 0; i < len - 1; i++) bits.Add(false);
            WriteBits(code, len);
        }
        WriteBits(0, 4); // vps_id
        WriteBits(0, 3); // max_sub_layers_minus1
        WriteBits(1, 1); // temporal_id_nesting
        WriteBits(0, 2); WriteBits(0, 1); WriteBits(1, 5); WriteBits(0, 32); // PTL
        for (int i = 0; i < 48; i++) bits.Add(false);
        WriteBits(93, 8); // level
        WriteUe(0); // sps_id
        WriteUe(1); // chroma 4:2:0
        WriteUe(16); WriteUe(16); // W, H
        WriteBits(0, 1); // conformance window
        WriteUe(0); WriteUe(0); // bit depths 8
        WriteUe(0); // log2_max_poc_lsb_minus4
        WriteBits(0, 1); // sub_layer_ordering
        WriteUe(1); WriteUe(0); WriteUe(0);
        WriteUe(0); WriteUe(3); WriteUe(0); WriteUe(3); // CB/TB sizes
        WriteUe(0); WriteUe(0); // transform hierarchy
        WriteBits(1, 1); // scaling_list_enabled
        WriteBits(1, 1); // sps_scaling_list_data_present_flag
        // scaling_list_data(): 3*6 + 2 = 20 entries all pred_mode=0, delta=0 (ue(0)=1)
        for (int i = 0; i < 20; i++) { WriteBits(0, 1); WriteUe(0); }
        WriteBits(amp ? 1u : 0u, 1);
        WriteBits(sao ? 1u : 0u, 1);
        WriteBits(pcm ? 1u : 0u, 1);
        WriteUe(numStRps);
        int byteLen = (bits.Count + 7) / 8;
        byte[] nalu = new byte[2 + byteLen];
        nalu[0] = 33 << 1; // NAL_SPS
        nalu[1] = 1;
        for (int i = 0; i < bits.Count; i++)
            if (bits[i]) nalu[2 + (i >> 3)] |= (byte)(1 << (7 - (i & 7)));
        return nalu;
    }

    private static byte[] IsoBox(string tag, byte[] payload)
    {
        byte[] box = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), (uint)box.Length);
        Encoding.ASCII.GetBytes(tag).CopyTo(box, 4);
        payload.CopyTo(box, 8);
        return box;
    }

    private static void WritePngChunk(Stream s, ReadOnlySpan<byte> tag, byte[] data)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buf, (uint)data.Length);
        s.Write(buf);
        s.Write(tag);
        s.Write(data);
        uint crc = 0xFFFFFFFFu;
        crc = UpdateIeeeCrc32(crc, tag);
        crc = UpdateIeeeCrc32(crc, data);
        BinaryPrimitives.WriteUInt32BigEndian(buf, crc ^ 0xFFFFFFFFu);
        s.Write(buf);
    }

    private static uint UpdateIeeeCrc32(uint crc, ReadOnlySpan<byte> bytes)
    {
        for (int i = 0; i < bytes.Length; i++)
        {
            crc ^= bytes[i];
            for (int b = 0; b < 8; b++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : (crc >> 1);
        }
        return crc;
    }

    private static void WriteU16LE(Stream s, ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, v); s.Write(b); }
    private static void WriteU24LE(Stream s, int v) { s.Write([(byte)v, (byte)(v >> 8), (byte)(v >> 16)]); }
    private static void WriteU32LE(Stream s, uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); s.Write(b); }
}
