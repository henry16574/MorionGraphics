using System.Buffers.Binary;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Drawing;
using Morion.Graphics.Filters;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Tests;

/// <summary>
/// Batch 2 核心 2D 表面、圖元、色彩管理、錄製重播與視圖控制項回歸測試。
/// </summary>
[TestClass]
public class CoreSurfaceAndViewsRegressionTests
{
    /// <summary>
    /// 測試 Matrix4x4F.CreatePerspective(near, far, fov) 於 near &lt; far 時應保留負號分母並產生正確 Z 投影。
    /// </summary>
    [TestMethod]
    public void Given_ValidNearLessThanFar_When_CreatePerspective_Then_UsesSignedDenominator()
    {
        // Arrange
        const float near = 1f, far = 100f;

        // Act
        Matrix4x4F m = Matrix4x4F.CreatePerspective(near, far, 60f);

        // Assert
        float expectedM33 = (far + near) / (near - far);
        Assert.AreEqual(expectedM33, m.M33, 1e-4f);
        Assert.IsTrue(m.M33 < 0f);
    }

    /// <summary>
    /// 測試 Color.ToHexArgb 與 FromHexRgba / TryParseHexRgba 應與既定 WPF #AARRGGBB 及 CSS #RRGGBBAA 順序一致。
    /// </summary>
    [TestMethod]
    public void Given_RgbaColor_When_RoundTripHexArgbAndHexRgba_Then_PreservesExactChannels()
    {
        // Arrange
        var c = new Color(0x11, 0x22, 0x33, 0x44);

        // Act
        string argb = c.ToHexArgb();
        string rgba = c.ToHexRgba();
        Color parsedArgb = Color.FromHex(argb);
        Color parsedRgba = Color.FromHexRgba(rgba);

        // Assert
        Assert.AreEqual("#44112233", argb);
        Assert.AreEqual("#11223344", rgba);
        Assert.AreEqual(c, parsedArgb);
        Assert.AreEqual(c, parsedRgba);
    }

    /// <summary>
    /// 測試 Rec.2020 應使用 BT.2020 OETF/EOTF 轉換曲線而非 sRGB 曲線。
    /// </summary>
    [TestMethod]
    public void Given_LowLinearValue_When_Rec2020FromLinear_Then_UsesBt2020TransferCurve()
    {
        // Arrange
        const float linear = 0.01f;

        // Act
        float bt2020 = ColorSpace.Rec2020.FromLinearComponent(linear);
        float srgb = ColorSpace.Srgb.FromLinearComponent(linear);
        float back = ColorSpace.Rec2020.ToLinearComponent(bt2020);

        // Assert
        Assert.AreEqual(0.045f, bt2020, 1e-5f);
        Assert.AreNotEqual(srgb, bt2020, 1e-3f);
        Assert.AreEqual(linear, back, 1e-5f);
    }

    /// <summary>
    /// 測試 ICC Profile 若缺少 rXYZ/gXYZ/bXYZ 或非 RGB 空間時，TryFromIccProfile 應回傳 false。
    /// </summary>
    [TestMethod]
    public void Given_IccProfileMissingRgbXyzTags_When_TryFromIccProfile_Then_ReturnsFalse()
    {
        // Arrange
        byte[] icc = new byte[160];
        "RGB "u8.CopyTo(icc.AsSpan(16, 4));
        "acsp"u8.CopyTo(icc.AsSpan(36, 4));
        BinaryPrimitives.WriteInt32BigEndian(icc.AsSpan(128, 4), 1);
        "desc"u8.CopyTo(icc.AsSpan(132, 4));
        BinaryPrimitives.WriteUInt32BigEndian(icc.AsSpan(136, 4), 144);
        BinaryPrimitives.WriteUInt32BigEndian(icc.AsSpan(140, 4), 16);

        // Act
        bool ok = ColorSpace.TryFromIccProfile(icc, out ColorSpace? cs);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(cs);
    }

    /// <summary>
    /// 測試外層局部子矩形 SaveLayer 內巢狀帶有 BackdropFilter 的 SaveLayer 不得發生 Span 越界例外。
    /// </summary>
    [TestMethod]
    public void Given_NestedBackdropFilterInsideBoundedSaveLayer_When_Render_Then_CompletesWithoutException()
    {
        // Arrange
        using var surface = new GraphicsSurface(new SoftwareGraphicsBackend(64, 64));

        // Act
        using (FrameCanvas c = surface.BeginFrame())
        {
            c.Clear(Color.Rgb(20, 40, 80));
            using (c.SaveLayer(new RectF(8, 8, 24, 24)))
            {
                c.FillRect(new RectF(10, 10, 16, 16), Brush.Solid(Color.Rgb(255, 0, 0)));
                var backdropPaint = new LayerPaint { BackdropFilter = ImageFilter.CreateBlur(1.5f, 1.5f) };
                using (c.SaveLayer(new RectF(12, 12, 12, 12), backdropPaint))
                {
                    c.FillRect(new RectF(14, 14, 8, 8), Brush.Solid(Color.Rgba(0, 255, 0, 128)));
                }
            }
        }
        byte[] outPx = new byte[64 * 64 * 4];
        bool copied = surface.TryCopyRgba(outPx);

        // Assert
        Assert.IsTrue(copied);
        int idx = ((16 * 64) + 16) * 4;
        Assert.AreEqual(255, outPx[idx + 3]);
    }

    /// <summary>
    /// 測試 Brush.Empty (BrushKind.None) 於 FillRect 時不得覆寫畫布像素。
    /// </summary>
    [TestMethod]
    public void Given_BrushEmpty_When_FillRect_Then_DoesNotModifyCanvas()
    {
        // Arrange
        using var surface = new GraphicsSurface(new SoftwareGraphicsBackend(16, 16));

        // Act
        using (FrameCanvas c = surface.BeginFrame())
        {
            c.Clear(Color.Rgb(10, 20, 30));
            c.FillRect(new RectF(0, 0, 16, 16), Brush.Empty);
        }
        byte[] outPx = new byte[16 * 16 * 4];
        surface.TryCopyRgba(outPx);

        // Assert
        Assert.AreEqual(10, outPx[0]);
        Assert.AreEqual(20, outPx[1]);
        Assert.AreEqual(30, outPx[2]);
    }

    /// <summary>
    /// 測試 CommandBuffer.PopStateByToken 於亂序彈出內層狀態時，必須正確調整 _saveCheckpoints 避免後續 Restore 多彈狀態。
    /// </summary>
    [TestMethod]
    public void Given_OutOfOrderScopeDispose_When_RestoreCalled_Then_KeepsCheckpointBalanced()
    {
        // Arrange
        using var buf = new CommandBuffer();
        int t1 = buf.RecordStatePush(CommandBuffer.StatePushKind.Transform);
        buf.PushSaveCheckpoint();
        buf.RecordStatePush(CommandBuffer.StatePushKind.Opacity);

        // Act
        buf.PopStateByToken(t1, CommandBuffer.StatePushKind.Transform);
        buf.RestoreSaveCheckpoint();

        // Assert
        int popOpacityCount = 0;
        foreach (DrawOp op in buf.Ops)
        {
            if (op.Kind == DrawOpKind.PopOpacity) popOpacityCount++;
        }
        Assert.AreEqual(1, popOpacityCount);
    }

    /// <summary>
    /// 測試 RecordedPicture V3 序列化／反序列化可完整保留 QrCode、ColorF、TwoPointConicalGradientShader 與 LocalMatrix，並精確更新串流位置。
    /// </summary>
    [TestMethod]
    public void Given_PictureWithQrAndConicalShaderAndColorF_When_SerializeRoundTrip_Then_PreservesResourcesAndStreamPosition()
    {
        // Arrange
        using var rec = new PictureRecorder();
        FrameCanvas canvas = rec.BeginRecording(128, 128);
        QrCodeMatrix qr = QrCodeEncoder.Encode("MORION");
        canvas.DrawQrCode(qr, new RectF(8, 8, 40, 40), Color.Black, Color.White);
        canvas.DrawLine(new PointF(100, 100), new PointF(20, 30), new Stroke(Color.Rgb(255, 0, 0), 2f));
        var conical = new TwoPointConicalGradientShader(
            new PointF(10, 10), 2f, new PointF(40, 40), 20f,
            [new GradientStop(0f, Color.Rgb(255, 0, 0)), new GradientStop(1f, Color.Rgb(0, 0, 255))],
            TileMode.Clamp,
            Transform2D.CreateTranslation(5f, 7f));
        var path = new VectorPath();
        path.AddRect(new RectF(50, 50, 40, 40));
        canvas.DrawPath(path, new Paint { Shader = conical, ColorF = new ColorF(0.9f, 0.1f, 0.2f, 1f) });
        RecordedPicture pic = rec.EndRecording();

        string tmpPath = Path.Combine(Path.GetTempPath(), $"morion_pic_{Guid.NewGuid():N}.mpic");
        try
        {
            using (var fs = File.Create(tmpPath))
            {
                pic.Serialize(fs);
                fs.Write(Encoding.ASCII.GetBytes("TAIL"));
            }

            // Act
            RecordedPicture restored;
            long posAfter;
            long fileLen;
            using (var fs = File.OpenRead(tmpPath))
            {
                fileLen = fs.Length;
                restored = RecordedPicture.Deserialize(fs);
                posAfter = fs.Position;
            }
            using var surface = new GraphicsSurface(new SoftwareGraphicsBackend(128, 128));
            int replayed;
            using (FrameCanvas replayCanvas = surface.BeginFrame())
            {
                replayCanvas.Clear(Color.White);
                FrameCanvas rc = replayCanvas;
                replayed = restored.Playback(ref rc, new RectF(0, 0, 128, 128));
            }

            // Assert
            Assert.AreEqual(fileLen - 4, posAfter);
            Assert.AreEqual(3, replayed);
        }
        finally
        {
            if (File.Exists(tmpPath)) File.Delete(tmpPath);
        }
    }

    /// <summary>
    /// 測試 RecordedPicture.Deserialize 遇到惡意超大元素計數時應拋出 InvalidDataException 而非 OOM。
    /// </summary>
    [TestMethod]
    public void Given_CorruptHugeElementCount_When_DeserializePicture_Then_ThrowsInvalidDataException()
    {
        // Arrange
        byte[] data = new byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0, 4), 0x4349504Du);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4, 4), 3);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(24, 4), 100_000_000);
        using var ms = new MemoryStream(data);

        // Act
        Action act = () => RecordedPicture.Deserialize(ms);

        // Assert
        Assert.ThrowsException<InvalidDataException>(act);
    }

    /// <summary>
    /// 測試 VectorPathRasterizer 於 Paint 同時具備偏移 Shader 與 ImageFilter 時，應於正確的畫布座標取樣著色器。
    /// </summary>
    [TestMethod]
    public void Given_PathWithShaderAndOffsetImageFilter_When_Rasterize_Then_SamplesShaderAtCanvasOrigin()
    {
        // Arrange
        byte[] buf = new byte[100 * 100 * 4];
        var path = new VectorPath();
        path.AddRect(new RectF(50, 50, 20, 20));
        var grad = Shader.CreateLinearGradient(
            new PointF(0, 0), new PointF(100, 0),
            [new GradientStop(0f, Color.Rgb(0, 0, 255)), new GradientStop(1f, Color.Rgb(255, 0, 0))]);
        var paint = new Paint { Shader = grad, ImageFilter = ImageFilter.CreateOffset(0f, 0f) };

        // Act
        VectorPathRasterizer.RasterizePath(buf, 100, 100, path, paint, Transform2D.Identity, 1f, new RectF(0, 0, 100, 100));

        // Assert
        int mid = ((60 * 100) + 60) * 4;
        Assert.IsTrue(buf[mid] > buf[mid + 2], $"Expected red > blue near x=60, got R={buf[mid]}, B={buf[mid + 2]}.");
        Assert.AreEqual(255, buf[mid + 3]);
    }

    /// <summary>
    /// 測試 Stroke.DashPattern 可正確通過 FrameCanvas 與 SoftwareGraphicsBackend 繪製間斷虛線。
    /// </summary>
    [TestMethod]
    public void Given_StrokeWithDashPattern_When_DrawLine_Then_ProducesVisibleGaps()
    {
        // Arrange
        using var surface = new GraphicsSurface(new SoftwareGraphicsBackend(100, 20));
        var stroke = new Stroke(Color.Rgb(255, 0, 0), Width: 4f, DashPhase: 0f, DashPattern: [10f, 10f]);

        // Act
        using (FrameCanvas c = surface.BeginFrame())
        {
            c.Clear(Color.Black);
            c.DrawLine(new PointF(0, 10), new PointF(80, 10), stroke);
        }
        byte[] outPx = new byte[100 * 20 * 4];
        surface.TryCopyRgba(outPx);

        // Assert
        int onPx = ((10 * 100) + 5) * 4;
        int gapPx = ((10 * 100) + 15) * 4;
        Assert.AreEqual(255, outPx[onPx]);
        Assert.AreEqual(0, outPx[gapPx]);
    }
}
