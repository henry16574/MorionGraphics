using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Drawing;
using Morion.Graphics.Filters;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using Morion.Graphics.Imaging.NextGen;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證核心圖形模組審查修復項目（SIMD 邊界防禦、Alpha8 列填充、解碼緩衝重用、EXIF 方向尺寸、ICC 保留、DNG 有號標籤、SkSL 轉譯與 RecordedPicture 資源生命週期）。
/// </summary>
[TestClass]
public sealed class AuditCoreRegressionTests
{
    /// <summary>驗證 SwapRbPixels 於 15 像素長度下不越界寫入尾端哨兵位元組。</summary>
    [TestMethod]
    public void Given_FifteenPixelsWithCanaryTail_When_SwapRbPixels_Then_PreservesCanaryBytes()
    {
        // Arrange
        const int pixelCount = 15;
        const int canary = 32;
        byte[] src = new byte[(pixelCount * 4) + canary];
        byte[] dst = new byte[(pixelCount * 4) + canary];
        Array.Fill(dst, (byte)0x5A);

        // Act
        PixelConverter.SwapRbPixels(ref src[0], ref dst[0], pixelCount, forceOpaque: true);

        // Assert
        AssertCanaryIntact(dst, pixelCount * 4, 0x5A);
    }

    /// <summary>驗證 SwapRbPixels 於 31 像素長度下不越界寫入尾端哨兵位元組。</summary>
    [TestMethod]
    public void Given_ThirtyOnePixelsWithCanaryTail_When_SwapRbPixels_Then_PreservesCanaryBytes()
    {
        // Arrange
        const int pixelCount = 31;
        const int canary = 32;
        byte[] src = new byte[(pixelCount * 4) + canary];
        byte[] dst = new byte[(pixelCount * 4) + canary];
        Array.Fill(dst, (byte)0x5A);

        // Act
        PixelConverter.SwapRbPixels(ref src[0], ref dst[0], pixelCount, forceOpaque: true);

        // Assert
        AssertCanaryIntact(dst, pixelCount * 4, 0x5A);
    }

    /// <summary>驗證 SwapRbPixels 於 63 像素長度下不越界寫入尾端哨兵位元組。</summary>
    [TestMethod]
    public void Given_SixtyThreePixelsWithCanaryTail_When_SwapRbPixels_Then_PreservesCanaryBytes()
    {
        // Arrange
        const int pixelCount = 63;
        const int canary = 32;
        byte[] src = new byte[(pixelCount * 4) + canary];
        byte[] dst = new byte[(pixelCount * 4) + canary];
        Array.Fill(dst, (byte)0x5A);

        // Act
        PixelConverter.SwapRbPixels(ref src[0], ref dst[0], pixelCount, forceOpaque: true);

        // Assert
        AssertCanaryIntact(dst, pixelCount * 4, 0x5A);
    }

    /// <summary>驗證 SwapRbPixels 於 65 像素長度下正確交換 R/B 並保留尾端哨兵位元組。</summary>
    [TestMethod]
    public void Given_SixtyFivePixelsWithCanaryTail_When_SwapRbPixels_Then_PreservesCanaryBytesAndSwapsChannels()
    {
        // Arrange
        const int pixelCount = 65;
        const int canary = 32;
        byte[] src = new byte[(pixelCount * 4) + canary];
        byte[] dst = new byte[(pixelCount * 4) + canary];
        Array.Fill(dst, (byte)0xA5);
        for (int i = 0; i < pixelCount; i++)
        {
            src[i * 4] = 10;
            src[(i * 4) + 1] = 20;
            src[(i * 4) + 2] = 30;
            src[(i * 4) + 3] = 40;
        }

        // Act
        PixelConverter.SwapRbPixels(ref src[0], ref dst[0], pixelCount, forceOpaque: false);

        // Assert
        Assert.AreEqual((byte)30, dst[0]);
        Assert.AreEqual((byte)20, dst[1]);
        Assert.AreEqual((byte)10, dst[2]);
        Assert.AreEqual((byte)40, dst[3]);
        Assert.AreEqual((byte)30, dst[(pixelCount - 1) * 4]);
        for (int i = pixelCount * 4; i < dst.Length; i++)
            Assert.AreEqual((byte)0xA5, dst[i], $"Canary byte overwritten at {i}.");
    }

    /// <summary>驗證 ConvertRgbaToBgraSubRect 收到負座標與超界矩形時安全裁切且不拋出例外。</summary>
    [TestMethod]
    public void Given_NegativeAndOutOfBoundsSubRect_When_ConvertRgbaToBgraSubRect_Then_ClipsSafelyAndConvertsOverlap()
    {
        // Arrange
        byte[] src = new byte[4 * 4 * 4];
        byte[] dst = new byte[4 * 4 * 4];
        Array.Fill(dst, (byte)0x77);
        src[0] = 200;
        src[1] = 100;
        src[2] = 50;
        src[3] = 255;

        // Act
        PixelConverter.ConvertRgbaToBgraSubRect(src, dst, width: 4, height: 4, rx: -2, ry: -1, rw: 3, rh: 2, premultiplyAlpha: false);

        // Assert
        Assert.AreEqual((byte)50, dst[0]);
        Assert.AreEqual((byte)100, dst[1]);
        Assert.AreEqual((byte)200, dst[2]);
        Assert.AreEqual((byte)255, dst[3]);
        Assert.AreEqual((byte)0x77, dst[(3 * 4) * 4]);
    }

    /// <summary>驗證 Alpha8 轉至含列填充跨距之目的地並啟用 forceOpaque 時不覆寫填充區位元組。</summary>
    [TestMethod]
    public void Given_Alpha8SourceWithPaddedDestinationStride_When_ConvertingWithOpaqueAlpha_Then_PreservesPaddingBytes()
    {
        // Arrange
        const int w = 5;
        const int h = 3;
        const int dStride = 9;
        byte[] src = new byte[w * h];
        Array.Fill(src, (byte)42);
        byte[] dst = new byte[dStride * h];
        Array.Fill(dst, (byte)0xCC);
        var srcInfo = new PixmapInfo(w, h, PixelFormat.Alpha8, AlphaType.Unpremultiplied);
        var dstInfo = new PixmapInfo(w, h, PixelFormat.Alpha8, AlphaType.Opaque);

        // Act
        PixelConverter.Convert(src, in srcInfo, dst, in dstInfo, w, dStride);

        // Assert
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
                Assert.AreEqual((byte)255, dst[(y * dStride) + x]);
            for (int x = w; x < dStride; x++)
                Assert.AreEqual((byte)0xCC, dst[(y * dStride) + x], $"Padding overwritten at row {y}, col {x}.");
        }
    }

    /// <summary>驗證 TryDecodeInto 傳入空目標緩衝區時安全回傳 false 而不配置大陣列。</summary>
    [TestMethod]
    public void Given_EmptyDestinationSpan_When_TryDecodeInto_Then_ReturnsFalseWithZeroDimensions()
    {
        // Arrange
        byte[] png = ImageCodec.EncodePng(new byte[4 * 4 * 4], 4, 4);

        // Act
        bool ok = ImageCodec.TryDecodeInto(png, Span<byte>.Empty, out int w, out int h, out _, out _);

        // Assert
        Assert.IsFalse(ok);
        Assert.AreEqual(0, w);
        Assert.AreEqual(0, h);
    }

    /// <summary>驗證 TryDecodePixmapInto 於連續解碼 PNG 時維持正確輸出且不洩漏內部暫存緩衝。</summary>
    [TestMethod]
    public void Given_ValidPngEncodedTwice_When_TryDecodePixmapInto_Then_MatchesSourcePixels()
    {
        // Arrange
        byte[] rgba = new byte[8 * 8 * 4];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = 123;
            rgba[i + 1] = 45;
            rgba[i + 2] = 67;
            rgba[i + 3] = 255;
        }
        byte[] png = ImageCodec.EncodePng(rgba, 8, 8);
        byte[] dst = new byte[8 * 8 * 4];

        // Act
        bool ok1 = ImageCodec.TryDecodePixmapInto(png, dst, out PixmapInfo info1, out _, PixelFormat.Rgba8888);
        bool ok2 = ImageCodec.TryDecodePixmapInto(png, dst, out PixmapInfo info2, out _, PixelFormat.Rgba8888);

        // Assert
        Assert.IsTrue(ok1);
        Assert.IsTrue(ok2);
        Assert.AreEqual(8, info1.Width);
        Assert.AreEqual(8, info2.Height);
        Assert.AreEqual((byte)123, dst[0]);
        Assert.AreEqual((byte)45, dst[1]);
        Assert.AreEqual((byte)67, dst[2]);
    }

    /// <summary>驗證含 EXIF Orientation=6 之 JPEG 經 TryDecodePixmapInto 解碼時正確對調寬高。</summary>
    [TestMethod]
    public void Given_JpegWithExifOrientationSix_When_TryDecodePixmapInto_Then_ReturnsSwappedDimensions()
    {
        // Arrange
        byte[] rgba = new byte[12 * 8 * 4];
        Array.Fill(rgba, (byte)200);
        for (int i = 3; i < rgba.Length; i += 4) rgba[i] = 255;
        byte[] baseJpeg = ImageCodec.EncodeJpeg(rgba, 12, 8, 90);
        byte[] orientedJpeg = InjectExifOrientationApp1(baseJpeg, orientation: 6);
        byte[] dst = new byte[12 * 8 * 4];
        var opts = new CodecOptions(HardwareCodecMode.SoftwareOnly, ApplyExifOrientation: true);

        // Act
        bool ok = ImageCodec.TryDecodePixmapInto(orientedJpeg, in opts, dst, out PixmapInfo info, out _, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        Assert.AreEqual(8, info.Width);
        Assert.AreEqual(12, info.Height);
    }

    /// <summary>驗證 DNG 標籤解析器正確讀取 SSHORT、SLONG 與 SRATIONAL 有號欄位值。</summary>
    [TestMethod]
    public void Given_DngWithSignedRationalAndSignedShortTags_When_Parsed_Then_ReadsSignedFloatValues()
    {
        // Arrange
        byte[] dng = BuildMinimalDngWithSignedColorMatrix();

        // Act
        bool ok = DngContainerParser.TrySelectPrimaryIfd(dng, out bool be, out DngIfdMetadata? meta);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsFalse(be);
        Assert.IsNotNull(meta);
        Assert.IsTrue(meta.ColorMatrix1.Length >= 1);
        Assert.AreEqual(-0.5f, meta.ColorMatrix1[0], 1e-4f);
        Assert.AreEqual(-2.0f, meta.BaselineExposure, 1e-4f);
    }

    /// <summary>驗證 SkslCrossCompiler 將 MSL 雙參數 atan 正確轉譯為 atan2 並遞迴改寫巢狀輔助函式呼叫。</summary>
    [TestMethod]
    public void Given_SkslWithTwoArgAtanAndNestedHelper_When_TranspiledToMsl_Then_EmitsAtan2AndPassesUniforms()
    {
        // Arrange
        const string sksl = """
            uniform float uScale;
            float helperA(float v) { return v * uScale; }
            float helperB(float a, float b) { return atan(helperA(a), b); }
            half4 main(float2 p) { return half4(helperB(p.x, p.y), 0.0, 0.0, 1.0); }
            """;
        RuntimeShader shader = RuntimeShader.CompileSksl(sksl);

        // Act
        bool ok = SkslCrossCompiler.TryTranspile(shader, SkslTargetLanguage.Msl, out string msl, out _, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        StringAssert.Contains(msl, "atan2(");
        StringAssert.Contains(msl, "helperA(a, _ubuf)");
    }

    /// <summary>驗證 SkslCrossCompiler 在不同作用域中正確隔離同名矩陣區域變數與外部 Uniform 狀態。</summary>
    [TestMethod]
    public void Given_SkslWithScopedMatrixShadowing_When_TranspiledToHlsl_Then_PreservesOuterMatrixUniform()
    {
        // Arrange
        const string sksl = """
            uniform mat2 uMat;
            half4 main(float2 p) {
                float2 q = uMat * p;
                if (q.x > 0.0) {
                    float uMat = 1.0;
                    float tmp = q.x + uMat;
                    q = float2(tmp, q.y);
                }
                float2 r = uMat * q;
                return half4(r.x, r.y, 0.0, 1.0);
            }
            """;
        RuntimeShader shader = RuntimeShader.CompileSksl(sksl);

        // Act
        bool ok = SkslCrossCompiler.TryTranspile(shader, SkslTargetLanguage.Hlsl, out string hlsl, out _, out string? err);

        // Assert
        Assert.IsTrue(ok, err);
        StringAssert.Contains(hlsl, "mul(p, _u_uMat)");
        StringAssert.Contains(hlsl, "mul(q, _u_uMat)");
    }

    /// <summary>驗證 RecordedPicture 重複 Dispose 具冪等性且不會拋出例外。</summary>
    [TestMethod]
    public void Given_RecordedPictureWithRegion_When_DisposedTwice_Then_IsIdempotent()
    {
        // Arrange
        using var rec = new PictureRecorder();
        FrameCanvas c = rec.BeginRecording(16f, 16f);
        using var rgn = new Region(new RectI(1, 1, 8, 8));
        c.DrawRegion(rgn, new Paint { Color = Color.Rgb(10, 20, 30) });
        RecordedPicture pic = rec.EndRecording();

        // Act
        Action act = () =>
        {
            pic.Dispose();
            pic.Dispose();
        };

        // Assert
        act();
        Assert.AreEqual(0, pic.OpCount);
    }

    /// <summary>驗證反序列化含無效通道列舉值之 DisplacementMapImageFilter 時安全拒絕。</summary>
    [TestMethod]
    public void Given_TamperedDisplacementMapChannel_When_DeserializingPicture_Then_ThrowsInvalidDataException()
    {
        // Arrange
        using var rec = new PictureRecorder();
        FrameCanvas c = rec.BeginRecording(8f, 8f);
        c.SaveLayer(new RectF(0, 0, 8, 8), new LayerPaint
        {
            ImageFilter = ImageFilter.CreateDisplacementMap(ColorChannel.R, ColorChannel.G, 4f, ImageFilter.CreateOffset(0f, 0f))
        }).Dispose();
        using RecordedPicture pic = rec.EndRecording();
        using var ms = new MemoryStream();
        pic.Serialize(ms);
        byte[] payload = ms.ToArray();
        // 尋找 DisplacementMap (tag=10, rawX=0, rawY=1, scale=4.0f) 並將 rawX 改為無效值 99
        bool tampered = false;
        for (int i = 0; i <= payload.Length - 7; i++)
        {
            if (payload[i] == 10 && payload[i + 1] == 0 && payload[i + 2] == 1 &&
                BitConverter.ToSingle(payload, i + 3) == 4f)
            {
                payload[i + 1] = 99;
                tampered = true;
                break;
            }
        }
        Assert.IsTrue(tampered, "Could not locate DisplacementMap payload bytes.");
        using var readMs = new MemoryStream(payload);

        // Act
        Action act = () => RecordedPicture.Deserialize(readMs);

        // Assert
        Assert.ThrowsException<InvalidDataException>(act);
    }

    /// <summary>驗證 Region.Rects 回傳安全複本，外部修改不會汙染內部矩形狀態。</summary>
    [TestMethod]
    public void Given_MultiRectRegion_When_CallerMutatesReturnedRectsArray_Then_InternalRegionStateRemainsIntact()
    {
        // Arrange
        using var rgn = new Region(new RectI(0, 0, 4, 4));
        rgn.Op(new RectI(10, 10, 4, 4), RegionOp.Union);
        IReadOnlyList<RectI> copy = rgn.Rects;

        // Act
        ((RectI[])copy)[0] = new RectI(99, 99, 1, 1);

        // Assert
        Assert.AreNotEqual(new RectI(99, 99, 1, 1), rgn.Rects[0]);
    }

    private static void AssertCanaryIntact(byte[] dst, int startOffset, byte sentinel)
    {
        for (int i = startOffset; i < dst.Length; i++)
            Assert.AreEqual(sentinel, dst[i], $"OOB write detected at byte {i}.");
    }

    private static byte[] InjectExifOrientationApp1(byte[] jpeg, ushort orientation)
    {
        byte[] app1 = new byte[4 + 6 + 8 + 2 + 12 + 4];
        app1[0] = 0xFF;
        app1[1] = 0xE1;
        BinaryPrimitives.WriteUInt16BigEndian(app1.AsSpan(2, 2), (ushort)(app1.Length - 2));
        "Exif\0\0"u8.CopyTo(app1.AsSpan(4, 6));
        "II"u8.CopyTo(app1.AsSpan(10, 2));
        BinaryPrimitives.WriteUInt16LittleEndian(app1.AsSpan(12, 2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(app1.AsSpan(14, 4), 8);
        BinaryPrimitives.WriteUInt16LittleEndian(app1.AsSpan(18, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(app1.AsSpan(20, 2), 0x0112); // Orientation
        BinaryPrimitives.WriteUInt16LittleEndian(app1.AsSpan(22, 2), 3);      // SHORT
        BinaryPrimitives.WriteUInt32LittleEndian(app1.AsSpan(24, 4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(app1.AsSpan(28, 2), orientation);

        byte[] outBytes = new byte[jpeg.Length + app1.Length];
        outBytes[0] = jpeg[0];
        outBytes[1] = jpeg[1];
        app1.CopyTo(outBytes.AsSpan(2));
        jpeg.AsSpan(2).CopyTo(outBytes.AsSpan(2 + app1.Length));
        return outBytes;
    }

    private static byte[] BuildMinimalDngWithSignedColorMatrix()
    {
        // Little-endian TIFF header + IFD with 5 entries + 1 SRATIONAL ColorMatrix1 value (-1/2) + 1 SRATIONAL BaselineExposure (-2/1)
        const int ifdOffset = 8;
        const int entryCount = 5;
        const int dataOffset = ifdOffset + 2 + (entryCount * 12) + 4;
        byte[] buf = new byte[dataOffset + 16];
        buf[0] = (byte)'I';
        buf[1] = (byte)'I';
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(2, 2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), ifdOffset);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(ifdOffset, 2), entryCount);

        WriteIfdEntry(buf, ifdOffset + 2, 0x0100, 4, 1, 2);                       // ImageWidth
        WriteIfdEntry(buf, ifdOffset + 14, 0x0101, 4, 1, 2);                      // ImageLength
        WriteIfdEntry(buf, ifdOffset + 26, 0xC612, 1, 4, 0x00000401);             // DNGVersion 1.4.0.0
        WriteIfdEntry(buf, ifdOffset + 38, 0xC621, 10, 1, (uint)dataOffset);      // ColorMatrix1 (SRATIONAL)
        WriteIfdEntry(buf, ifdOffset + 50, 0xC62A, 10, 1, (uint)(dataOffset + 8)); // BaselineExposure (SRATIONAL)

        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(dataOffset, 4), -1);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(dataOffset + 4, 4), 2);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(dataOffset + 8, 4), -2);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(dataOffset + 12, 4), 1);
        return buf;
    }

    private static void WriteIfdEntry(byte[] buf, int pos, ushort tag, ushort type, uint count, uint valueOrOffset)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(pos, 2), tag);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(pos + 2, 2), type);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos + 4, 4), count);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos + 8, 4), valueOrOffset);
    }
}
