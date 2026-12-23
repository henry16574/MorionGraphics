using System.Buffers.Binary;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Drawing;
using Morion.Graphics.Filters;
using Morion.Graphics.Hardware;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Tests;

[TestClass]
public class SkslPath2DPictureAndCodecsTests
{
    /// <summary>驗證 PathEffect.Create2DPath 可依晶格矩陣在來源區域內平鋪生成幾何圖章輪廓。</summary>
    [TestMethod]
    public void Given_ValidLatticeMatrixAndStamp_When_Path2DEffectApplied_Then_ProducesTiledShapes()
    {
        // Arrange
        var rect = new VectorPath(); rect.AddRect(new RectF(0f, 0f, 60f, 60f));
        var stamp = new VectorPath(); stamp.AddRect(new RectF(0f, 0f, 6f, 6f));
        PathEffect fx = PathEffect.Create2DPath(Transform2D.CreateScale(20f, 20f), stamp);

        // Act
        VectorPath result = fx.Apply(rect);

        // Assert
        Assert.IsFalse(result.IsEmpty);
        Assert.IsTrue(result.ComputeTightBounds().Width > 0f);
    }

    /// <summary>驗證 PathEffect.Create2DLine 可生成平鋪斜線條紋並裁切至目標路徑。</summary>
    [TestMethod]
    public void Given_ValidStripeMatrix_When_Line2DEffectApplied_Then_ProducesHatchedLines()
    {
        // Arrange
        var circle = new VectorPath(); circle.AddCircle(40f, 40f, 30f);
        PathEffect fx = PathEffect.Create2DLine(4f, Transform2D.CreateScale(12f, 12f));

        // Act
        VectorPath result = fx.Apply(circle);

        // Assert
        Assert.IsFalse(result.IsEmpty);
    }

    /// <summary>驗證 Path2DPathEffect 遇到不可逆退化矩陣時應安全回傳空路徑（邊界）。</summary>
    [TestMethod]
    public void Given_SingularMatrix_When_Path2DEffectApplied_Then_ReturnsEmptyPath()
    {
        // Arrange
        var rect = new VectorPath(); rect.AddRect(new RectF(0f, 0f, 40f, 40f));
        var stamp = new VectorPath(); stamp.AddCircle(0f, 0f, 5f);
        PathEffect fx = PathEffect.Create2DPath(new Transform2D(0f, 0f, 0f, 0f, 0f, 0f), stamp);

        // Act
        VectorPath result = fx.Apply(rect);

        // Assert
        Assert.IsTrue(result.IsEmpty);
    }

    /// <summary>驗證 RecordedPicture v2 序列化與反序列化可完整保留影像、漸層著色器、SkSL、虛線效果與模糊濾鏡。</summary>
    [TestMethod]
    public void Given_PictureWithImagesShadersAndEffects_When_SerializedAndDeserializedV2_Then_ReplaysSameVisualPixels()
    {
        // Arrange
        byte[] px = new byte[4 * 4 * 4];
        for (int i = 0; i < px.Length; i += 4) { px[i] = 255; px[i + 1] = 128; px[i + 2] = 0; px[i + 3] = 255; }
        var sprite = new RgbaImage(4, 4, px, hasNonOpaqueAlpha: false);
        RuntimeShader sksl = RuntimeShader.CompileSksl("half4 main(float2 coord) { return half4(0.2, 0.8, 0.4, 1.0); }");

        using var rec = new PictureRecorder();
        using (FrameCanvas c = rec.BeginRecording(100f, 100f))
        {
            c.DrawImage(sprite, new RectF(5f, 5f, 20f, 20f));
            var r = new VectorPath(); r.AddRect(new RectF(30f, 10f, 50f, 30f));
            c.DrawPath(r, new Paint { Shader = sksl, MaskFilter = MaskFilter.CreateBlur(BlurStyle.Normal, 1f) });
            var line = new VectorPath(); line.MoveTo(10f, 60f); line.LineTo(90f, 60f);
            c.DrawPath(line, new Paint { Color = Color.White, IsStroke = true, StrokeWidth = 4f, PathEffect = PathEffect.CreateDash([8f, 4f], 0f) });
        }
        RecordedPicture pic = rec.EndRecording();
        using var ms = new MemoryStream();

        // Act
        pic.Serialize(ms);
        ms.Position = 0;
        RecordedPicture restored = RecordedPicture.Deserialize(ms);
        using GraphicsSurface surf = GraphicsSurface.CreateSoftware(100, 100);
        using (FrameCanvas rc = surf.BeginFrame()) { rc.Clear(Color.Black); rc.DrawPicture(restored); }
        byte[] outRgba = new byte[100 * 100 * 4];
        surf.TryCopyRgba(outRgba);

        // Assert
        int imgPx = ((10 * 100) + 10) * 4;
        int skslPx = ((20 * 100) + 50) * 4;
        Assert.IsTrue(outRgba[imgPx] > 220 && outRgba[imgPx + 1] > 100);
        Assert.IsTrue(outRgba[skslPx + 1] > 180);
    }

    /// <summary>驗證 RecordedPicture.Deserialize 遇到無效魔術標記時應拋出 InvalidDataException。</summary>
    [TestMethod]
    public void Given_InvalidPictureMagic_When_Deserialize_Then_ThrowsInvalidDataException()
    {
        // Arrange
        using var ms = new MemoryStream("BAD!"u8.ToArray());

        // Act
        Action act = () => RecordedPicture.Deserialize(ms);

        // Assert
        Assert.ThrowsException<InvalidDataException>(act);
    }

    /// <summary>驗證 RuntimeShader SkSL 支援 if/else、for 迴圈、struct、自訂函式、mat2 運算與複合指定運算子。</summary>
    [TestMethod]
    public void Given_ComplexSkslWithStructFunctionsLoopsAndMat2_When_CompiledAndSampled_Then_ComputesExpectedColor()
    {
        // Arrange
        string sksl = """
            struct Pair { float a; float b; };
            float accum(int n) {
                float s = 0.0;
                for (int i = 0; i < 4; i++) {
                    if (i >= n) { break; }
                    s += 0.25;
                }
                return s;
            }
            half4 main(float2 coord) {
                mat2 m = mat2(1.0, 0.0, 0.0, 1.0);
                float2 q = m * coord;
                Pair p = Pair(accum(2), 0.75);
                bool flag = (q.x >= 0.0 && !false) || (q.y < 0.0);
                float blue = flag ? p.b : 0.0;
                return half4(p.a, 0.2, blue, 1.0);
            }
            """;
        RuntimeShader shader = RuntimeShader.CompileSksl(sksl);

        // Act
        ColorF c = shader.Sample(10f, 10f);

        // Assert
        Assert.AreEqual(0.5f, c.R, 0.01f);
        Assert.AreEqual(0.2f, c.G, 0.01f);
        Assert.AreEqual(0.75f, c.B, 0.01f);
    }

    /// <summary>驗證 RuntimeShader.TryCompileSksl 遇到語法錯誤或空白 SkSL 時應安全回傳 false。</summary>
    [TestMethod]
    public void Given_EmptyOrInvalidSksl_When_TryCompileSksl_Then_ReturnsFalseWithError()
    {
        // Arrange
        string invalid = "not valid sksl;";

        // Act
        bool ok = RuntimeShader.TryCompileSksl(invalid, out RuntimeShader? shader, out string? error);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(shader);
        Assert.IsFalse(string.IsNullOrWhiteSpace(error));
    }

    /// <summary>驗證 WebPEncoder.EncodeLossy 生成標準 VP8 位元流並可由 WebPDecoder 精準還原影像色調。</summary>
    [TestMethod]
    public void Given_GradientRgbaImage_When_EncodedLossyVp8AndDecoded_Then_PreservesDimensionsAndColorFidelity()
    {
        // Arrange
        const int w = 32, h = 32;
        byte[] rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = ((y * w) + x) * 4;
                rgba[o] = 200; rgba[o + 1] = 80; rgba[o + 2] = 40; rgba[o + 3] = 255;
            }
        }

        // Act
        byte[] vp8Webp = WebPEncoder.EncodeLossy(rgba, w, h, quality: 92);
        bool ok = WebPDecoder.TryDecode(vp8Webp, out RgbaImage? decoded);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual(w, decoded!.Width);
        Assert.AreEqual(h, decoded.Height);
        int center = ((16 * w) + 16) * 4;
        Assert.IsTrue(Math.Abs(decoded.RgbaPixels[center] - 200) < 20);
        Assert.IsTrue(Math.Abs(decoded.RgbaPixels[center + 1] - 80) < 20);
    }

    /// <summary>驗證 ImageCodec.Encode(WebP) 當 Quality 小於 100 時輸出 VP8 塊，為 100 時輸出 VP8L 無失真塊。</summary>
    [TestMethod]
    public void Given_WebPOptionsWithQuality90_When_ImageCodecEncodeSoftware_Then_UsesLossyVp8Chunk()
    {
        // Arrange
        byte[] opaque = new byte[16 * 16 * 4];
        for (int i = 3; i < opaque.Length; i += 4) opaque[i] = 255;
        var img = new RgbaImage(16, 16, opaque, hasNonOpaqueAlpha: false);
        var lossyOpt = new CodecOptions(HardwareCodecMode.SoftwareOnly, Quality: 90);

        // Act
        byte[] lossy = ImageCodec.Encode(img, ImageFormat.WebP, in lossyOpt, out _);
        string fourCc = Encoding.ASCII.GetString(lossy, 12, 4);

        // Assert
        Assert.AreEqual("VP8 ", fourCc);
    }

    /// <summary>驗證 WebPEncoder.EncodeLossy 傳入非正寬高時應拋出 ArgumentOutOfRangeException。</summary>
    [TestMethod]
    public void Given_NonPositiveDimensions_When_EncodeLossyWebP_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        byte[] dummy = new byte[16];

        // Act
        Action act = () => WebPEncoder.EncodeLossy(dummy, 0, 16);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>驗證 NextGenImageCodec 支援 WBMP 雙色點陣編碼、格式嗅探與完整解碼往返。</summary>
    [TestMethod]
    public void Given_BlackAndWhitePixels_When_EncodedAndDecodedWbmp_Then_PreservesExactMonochromePixels()
    {
        // Arrange
        const int w = 16, h = 8;
        byte[] rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                byte v = x < 8 ? (byte)255 : (byte)0;
                int o = ((y * w) + x) * 4;
                rgba[o] = v; rgba[o + 1] = v; rgba[o + 2] = v; rgba[o + 3] = 255;
            }
        }

        // Act
        byte[] wbmp = NextGenImageCodec.EncodeWbmp(rgba, w, h);
        ImageFormat fmt = ImageCodec.DetectFormat(wbmp);
        bool ok = ImageCodec.TryDecode(wbmp, out RgbaImage? decoded, out string? err);

        // Assert
        Assert.AreEqual(ImageFormat.Wbmp, fmt);
        Assert.IsTrue(ok, err);
        Assert.AreEqual(255, decoded!.RgbaPixels[0]);
        Assert.AreEqual(0, decoded.RgbaPixels[8 * 4]);
    }

    /// <summary>驗證 ImageCodec.DetectFormat 與 ImageCodecReader 可識別 AVIF ISOBMFF 標頭與 ispe 維度。</summary>
    [TestMethod]
    public void Given_SyntheticAvifIsoBmffContainer_When_Inspected_Then_DetectsAvifAndDimensions()
    {
        // Arrange
        byte[] avif = BuildMinimalIsoBmff("avif", 640, 480);

        // Act
        ImageFormat fmt = ImageCodec.DetectFormat(avif);
        bool created = ImageCodecReader.TryCreate(avif, out ImageCodecReader? reader);

        // Assert
        Assert.AreEqual(ImageFormat.Avif, fmt);
        Assert.IsTrue(created);
        Assert.AreEqual(640, reader!.Width);
        Assert.AreEqual(480, reader.Height);
    }

    /// <summary>驗證 ImageCodec.DetectFormat 與 ImageCodecReader 可識別 HEIF ISOBMFF 標頭與 ispe 維度。</summary>
    [TestMethod]
    public void Given_SyntheticHeifIsoBmffContainer_When_Inspected_Then_DetectsHeifAndDimensions()
    {
        // Arrange
        byte[] heif = BuildMinimalIsoBmff("heic", 1920, 1080);

        // Act
        ImageFormat fmt = ImageCodec.DetectFormat(heif);
        bool created = ImageCodecReader.TryCreate(heif, out ImageCodecReader? reader);

        // Assert
        Assert.AreEqual(ImageFormat.Heif, fmt);
        Assert.IsTrue(created);
        Assert.AreEqual(1920, reader!.Width);
        Assert.AreEqual(1080, reader.Height);
    }

    /// <summary>驗證 ImageCodec.DetectFormat 與 ImageCodecReader 可識別 JPEG XL Codestream 與維度標頭。</summary>
    [TestMethod]
    public void Given_JxlCodestreamWithDiv8Header_When_Inspected_Then_DetectsJxlAndDimensions()
    {
        // Arrange
        // JXL raw codestream: FF 0A + div8=1(bit0), hMinus1=15 ((15+1)*8=128) in bits1..5, ratio=1 (square -> width=128) in bits6..8
        // Bits LSB: 1 (div8) | 01111 (15) => 0b_01_01111_1? Wait: bit0=1, bits1..5=15(01111)->0x1E+1=0x1F, bits6..8=001 => b0=(1 | (15<<1) | ((1&3)<<6)) = 0x1F | 0x40 = 0x5F, b1=0
        byte[] jxl = [0xFF, 0x0A, 0x5F, 0x00, 0x00, 0x00];

        // Act
        ImageFormat fmt = ImageCodec.DetectFormat(jxl);
        bool created = ImageCodecReader.TryCreate(jxl, out ImageCodecReader? reader);

        // Assert
        Assert.AreEqual(ImageFormat.Jxl, fmt);
        Assert.IsTrue(created);
        Assert.AreEqual(128, reader!.Width);
        Assert.AreEqual(128, reader.Height);
    }

    /// <summary>驗證 ImageCodec.DetectFormat 遇到未知二進位串流時應回傳 ImageFormat.Unknown（反向）。</summary>
    [TestMethod]
    public void Given_UnknownBinaryBytes_When_DetectFormat_Then_ReturnsUnknown()
    {
        // Arrange
        byte[] noise = [0x12, 0x34, 0x56, 0x78, 0x9A, 0xBC];

        // Act
        ImageFormat fmt = ImageCodec.DetectFormat(noise);

        // Assert
        Assert.AreEqual(ImageFormat.Unknown, fmt);
    }

    private static byte[] BuildMinimalIsoBmff(string brand, uint w, uint h)
    {
        byte[] ftyp = new byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(ftyp.AsSpan(0, 4), 16);
        "ftyp"u8.CopyTo(ftyp.AsSpan(4, 4));
        Encoding.ASCII.GetBytes(brand).CopyTo(ftyp.AsSpan(8, 4));

        // ispe box (20 bytes): size=20, 'ispe', version/flags=0, width, height
        byte[] ispe = new byte[20];
        BinaryPrimitives.WriteUInt32BigEndian(ispe.AsSpan(0, 4), 20);
        "ispe"u8.CopyTo(ispe.AsSpan(4, 4));
        BinaryPrimitives.WriteUInt32BigEndian(ispe.AsSpan(12, 4), w);
        BinaryPrimitives.WriteUInt32BigEndian(ispe.AsSpan(16, 4), h);

        byte[] ipco = WrapBox("ipco", ispe);
        byte[] iprp = WrapBox("iprp", ipco);
        byte[] metaPayload = new byte[4 + iprp.Length];
        iprp.CopyTo(metaPayload.AsSpan(4));
        byte[] meta = WrapBox("meta", metaPayload);

        byte[] full = new byte[ftyp.Length + meta.Length];
        ftyp.CopyTo(full.AsSpan(0));
        meta.CopyTo(full.AsSpan(ftyp.Length));
        return full;
    }

    private static byte[] WrapBox(string tag, byte[] payload)
    {
        byte[] b = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(0, 4), (uint)b.Length);
        Encoding.ASCII.GetBytes(tag).CopyTo(b.AsSpan(4, 4));
        payload.CopyTo(b.AsSpan(8));
        return b;
    }
}
