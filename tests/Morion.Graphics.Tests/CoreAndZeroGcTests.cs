using System.Buffers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics;
using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Tests;

[TestClass]
public sealed class CoreAndZeroGcTests
{
    private static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];
    private static readonly PointF[] TrianglePoints = [new(10f, 10f), new(50f, 12f), new(30f, 52f)];
    private static readonly PointF[] PolylinePoints = [new(4f, 8f), new(24f, 18f), new(48f, 10f)];
    private static readonly GradientStop[] DualStops = [new(0f, Color.Rgb(20, 80, 180)), new(1f, Color.Rgb(200, 230, 255))];

    private static void RecordAllCorePrimitives(CommandBuffer buffer)
    {
        using FrameCanvas canvas = new(buffer);
        canvas.Clear(Color.Rgb(12, 20, 34));
        using (canvas.Clip(new RectF(2f, 2f, 60f, 60f)))
        using (canvas.Translate(1f, 1f))
        using (canvas.Opacity(0.85f))
        {
            canvas.FillRect(new RectF(4f, 4f, 20f, 20f), Color.Rgb(64, 140, 240));
            canvas.FillRoundRect(new RectF(8f, 8f, 36f, 24f), 6f, Color.Rgb(30, 160, 120));
            canvas.StrokeRect(new RectF(6f, 6f, 40f, 30f), new Stroke(Color.White, 1.5f));
            canvas.FillEllipse(new RectF(20f, 20f, 18f, 14f), Color.Rgba(255, 210, 80, 200));
            canvas.DrawLine(new PointF(4f, 50f), new PointF(56f, 50f), new Stroke(Color.White, 2f));
            canvas.DrawPolyline(new Stroke(Color.Rgb(180, 220, 255), 1.5f), PolylinePoints);
            canvas.FillPolygon(Color.Rgba(120, 180, 255, 160), TrianglePoints);
            canvas.FillLinearGradient(new RectF(4f, 32f, 48f, 12f), 90f, 4f, DualStops);
            canvas.FillRadialGradient(new RectF(32f, 8f, 24f, 24f), new PointF(0.5f, 0.5f), 0.75f, 6f, DualStops);
            canvas.FillGlass(new RectF(10f, 10f, 32f, 20f), 6f, GlassStyle.VistaDefault);
            canvas.DrawSvgPath("M 6 6 L 26 6 L 26 26 Z", new RectF(6f, 6f, 20f, 20f), 20f, 20f, Color.Rgb(240, 120, 90), 1f);
        }
    }

    /// <summary>
    /// 測試解析 3 碼短十六進位色碼 (#RGB) 時應展開為完整不透明色彩
    /// </summary>
    [TestMethod]
    public void Given_ShortRgbHex_When_TryParseHex_Then_ExpandsToOpaqueColor()
    {
        // Arrange
        const string hex = "#3A7";

        // Act
        bool parsed = Color.TryParseHex(hex, out Color color);

        // Assert
        Assert.IsTrue(parsed);
        Assert.AreEqual(new Color(0x33, 0xAA, 0x77, 0xFF), color);
    }

    /// <summary>
    /// 測試解析 4 碼短含透明度十六進位色碼 (#ARGB) 時應正確解碼 RGBA 四通道
    /// </summary>
    [TestMethod]
    public void Given_ShortArgbHex_When_TryParseHex_Then_ExpandsAlphaAndChannels()
    {
        // Arrange
        const string hex = "#8F24";

        // Act
        bool parsed = Color.TryParseHex(hex, out Color color);

        // Assert
        Assert.IsTrue(parsed);
        Assert.AreEqual(new Color(0xFF, 0x22, 0x44, 0x88), color);
    }

    /// <summary>
    /// 測試解析 6 碼十六進位色碼 (#RRGGBB) 時應設定不透明度為 255
    /// </summary>
    [TestMethod]
    public void Given_RgbHex_When_TryParseHex_Then_ReturnsOpaqueColor()
    {
        // Arrange
        const string hex = "#1E90FF";

        // Act
        bool parsed = Color.TryParseHex(hex, out Color color);

        // Assert
        Assert.IsTrue(parsed);
        Assert.AreEqual(new Color(0x1E, 0x90, 0xFF, 0xFF), color);
    }

    /// <summary>
    /// 測試解析 8 碼十六進位色碼 (#AARRGGBB) 時應正確保留自訂 Alpha 通道
    /// </summary>
    [TestMethod]
    public void Given_ArgbHex_When_TryParseHex_Then_PreservesAlphaChannel()
    {
        // Arrange
        const string hex = "#80204060";

        // Act
        bool parsed = Color.TryParseHex(hex, out Color color);

        // Assert
        Assert.IsTrue(parsed);
        Assert.AreEqual(new Color(0x20, 0x40, 0x60, 0x80), color);
    }

    /// <summary>
    /// 測試傳入無效字串給 TryParseHex 時應回傳 false 且輸出 Transparent
    /// </summary>
    [TestMethod]
    public void Given_InvalidHexString_When_TryParseHex_Then_ReturnsFalse()
    {
        // Arrange
        const string invalidHex = "#ZZZZZZ";

        // Act
        bool parsed = Color.TryParseHex(invalidHex, out Color color);

        // Assert
        Assert.IsFalse(parsed);
        Assert.AreEqual(Color.Transparent, color);
    }

    /// <summary>
    /// 測試將平移與 90 度旋轉矩陣相乘並轉換座標點時應得到精確二維變換結果
    /// </summary>
    [TestMethod]
    public void Given_TranslationAndRotationMatrices_When_MultiplyAndTransformPoint_Then_ComputesExpectedCoordinates()
    {
        // Arrange
        Transform2D rotation = Transform2D.CreateRotationDegrees(90f);
        Transform2D translation = Transform2D.CreateTranslation(10f, 5f);
        Transform2D combined = Transform2D.Multiply(rotation, translation);
        var point = new PointF(4f, 0f);

        // Act
        PointF transformed = combined.TransformPoint(point);

        // Assert
        Assert.AreEqual(10f, transformed.X, 0.01f);
        Assert.AreEqual(9f, transformed.Y, 0.01f);
    }

    /// <summary>
    /// 測試重複使用 CommandBuffer 與 FrameCanvas 繪製複合幾何圖元時，穩態迴圈應達到零 GC 配置
    /// </summary>
    [TestMethod]
    public void Given_WarmedUpCommandBuffer_When_RecordingSteadyStateFrames_Then_AllocatesZeroManagedBytes()
    {
        // Arrange
        using var buffer = new CommandBuffer(64);
        buffer.Reset();
        RecordAllCorePrimitives(buffer);
        buffer.Reset();
        RecordAllCorePrimitives(buffer);

        // Act
        long beforeBytes = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            buffer.Reset();
            RecordAllCorePrimitives(buffer);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - beforeBytes;

        // Assert
        Assert.AreEqual(0L, allocated);
        Assert.IsTrue(buffer.OpCount > 0);
    }

    /// <summary>
    /// 測試 DrawBoxBorders 傳入 None 樣式時不應寫入任何邊框繪圖指令
    /// </summary>
    [TestMethod]
    public void Given_NoneBorderStyle_When_DrawBoxBorders_Then_EmitsZeroCommands()
    {
        // Arrange
        using var buffer = new CommandBuffer(16);
        BoxBorders borders = BoxBorders.Uniform(BoxBorderStyle.None, 2f, Color.White);

        // Act
        using (var canvas = new FrameCanvas(buffer))
        {
            canvas.DrawBoxBorders(new RectF(4f, 4f, 40f, 20f), borders);
        }

        // Assert
        Assert.AreEqual(0, buffer.OpCount);
    }

    /// <summary>
    /// 測試 DrawBoxBorders 傳入 Single 樣式時應為四邊寫入單線段邊框指令
    /// </summary>
    [TestMethod]
    public void Given_SingleBorderStyle_When_DrawBoxBorders_Then_EmitsFourLineOps()
    {
        // Arrange
        using var buffer = new CommandBuffer(16);
        BoxBorders borders = BoxBorders.Uniform(BoxBorderStyle.Single, 2f, Color.White);

        // Act
        using (var canvas = new FrameCanvas(buffer))
        {
            canvas.DrawBoxBorders(new RectF(4f, 4f, 40f, 20f), borders);
        }

        // Assert
        Assert.AreEqual(4, buffer.OpCount);
    }

    /// <summary>
    /// 測試 DrawBoxBorders 傳入 Dashed 樣式時應寫入帶虛線旗標的四邊線段指令
    /// </summary>
    [TestMethod]
    public void Given_DashedBorderStyle_When_DrawBoxBorders_Then_EmitsFourDashedLineOps()
    {
        // Arrange
        using var buffer = new CommandBuffer(16);
        BoxBorders borders = BoxBorders.Uniform(BoxBorderStyle.Dashed, 2f, Color.Rgb(255, 180, 0));

        // Act
        using (var canvas = new FrameCanvas(buffer))
        {
            canvas.DrawBoxBorders(new RectF(4f, 4f, 40f, 20f), borders);
        }

        // Assert
        Assert.AreEqual(4, buffer.OpCount);
        Assert.IsTrue(buffer.Ops[0].FlagA);
    }

    /// <summary>
    /// 測試 DrawBoxBorders 傳入 Dotted 樣式時應為四邊寫入圓頭點線指令
    /// </summary>
    [TestMethod]
    public void Given_DottedBorderStyle_When_DrawBoxBorders_Then_EmitsFourDottedRoundCapOps()
    {
        // Arrange
        using var buffer = new CommandBuffer(16);
        BoxBorders borders = BoxBorders.Uniform(BoxBorderStyle.Dotted, 2f, Color.Rgb(80, 220, 120));

        // Act
        using (var canvas = new FrameCanvas(buffer))
        {
            canvas.DrawBoxBorders(new RectF(4f, 4f, 40f, 20f), borders);
        }

        // Assert
        Assert.AreEqual(4, buffer.OpCount);
        Assert.AreEqual(2f, buffer.Ops[0].ScalarA);
        Assert.IsTrue(buffer.Ops[0].FlagA);
    }

    /// <summary>
    /// 測試 DrawBoxBorders 傳入 Double 樣式時應為每條邊繪製內外雙線段（共 8 筆指令）
    /// </summary>
    [TestMethod]
    public void Given_DoubleBorderStyle_When_DrawBoxBorders_Then_EmitsEightLineOps()
    {
        // Arrange
        using var buffer = new CommandBuffer(16);
        BoxBorders borders = BoxBorders.Uniform(BoxBorderStyle.Double, 3f, Color.White);

        // Act
        using (var canvas = new FrameCanvas(buffer))
        {
            canvas.DrawBoxBorders(new RectF(4f, 4f, 40f, 20f), borders);
        }

        // Assert
        Assert.AreEqual(8, buffer.OpCount);
    }

    /// <summary>
    /// 測試透過 GraphicsSurface.CreateSoftware 繪圖並使用 IBufferWriter 編碼 PNG 後應可完整還原解碼
    /// </summary>
    [TestMethod]
    public void Given_SoftwareGraphicsSurface_When_DrawAndEncodePng_Then_ProducesValidRoundTripPng()
    {
        // Arrange
        using GraphicsSurface surface = GraphicsSurface.CreateSoftware(64, 64);
        var writer = new ArrayBufferWriter<byte>(4096);

        // Act
        using (FrameCanvas frame = surface.BeginFrame())
        {
            frame.Clear(Color.Rgb(20, 32, 52));
            frame.FillRoundRect(new RectF(8f, 8f, 48f, 32f), 8f, Color.Rgb(64, 160, 255));
            frame.FillGlass(new RectF(10f, 10f, 44f, 16f), 4f, GlassStyle.VistaDefault);
            frame.DrawText("OK", new RectF(10f, 42f, 44f, 16f), new TextStyle("Segoe UI", 12f, Color.White));
        }
        surface.EncodePng(writer);

        // Assert
        CollectionAssert.AreEqual(PngSignature, writer.WrittenSpan[..8].ToArray());
        Assert.IsTrue(PngCodec.TryDecode(writer.WrittenSpan, out RgbaImage? decoded, out string? error), error);
        Assert.AreEqual(64, decoded.Width);
        Assert.AreEqual(64, decoded.Height);
    }

    /// <summary>
    /// 測試 TryCopyRgba 目標 Span 容量小於畫面需求時應安全回傳 false
    /// </summary>
    [TestMethod]
    public void Given_UndersizedDestinationSpan_When_TryCopyRgba_Then_ReturnsFalse()
    {
        // Arrange
        using GraphicsSurface surface = GraphicsSurface.CreateSoftware(32, 32);
        byte[] tooSmall = new byte[16];

        // Act
        bool copied = surface.TryCopyRgba(tooSmall);

        // Assert
        Assert.IsFalse(copied);
    }
}
