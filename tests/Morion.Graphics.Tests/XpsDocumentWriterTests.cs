using System.IO.Compression;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Documents;
using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Typography;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Tests;

/// <summary>驗證 OpenXPS 向量文件寫入器之幾何格式、筆刷、狀態堆疊、資源嵌入、關聯與例外防禦。</summary>
[TestClass]
public sealed class XpsDocumentWriterTests
{
    private static readonly XNamespace XpsNs = "http://schemas.microsoft.com/xps/2005/06";
    private static readonly XNamespace RelsNs = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace CtNs = "http://schemas.openxmlformats.org/package/2006/content-types";
    private static readonly XNamespace DcNs = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace CpNs = "http://schemas.openxmlformats.org/package/2006/metadata/core-properties";
    private static readonly string[] ExpectedContentTypeExtensions = ["png", "ttf", "rels", "xml", "fdseq", "fdoc", "fpage"];

    private delegate void DrawPageAction(ref FrameCanvas canvas);

    /// <summary>驗證建構子傳入 null 輸出串流時應拋出 ArgumentNullException。</summary>
    [TestMethod]
    public void Given_NullOutputStream_When_ConstructingXpsDocumentWriter_Then_ThrowsArgumentNullException()
    {
        // Arrange
        Stream? nullStream = null;

        // Act
        Action act = () => _ = new XpsDocumentWriter(nullStream!);

        // Assert
        Assert.ThrowsException<ArgumentNullException>(act);
    }

    /// <summary>驗證上一頁尚未結束前再次呼叫 BeginPage 應拋出 InvalidOperationException。</summary>
    [TestMethod]
    public void Given_ActivePage_When_BeginPageCalledAgain_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        using var ms = new MemoryStream();
        using var xps = new XpsDocumentWriter(ms);
        using FrameCanvas page = xps.BeginPage(200f, 200f);

        // Act
        Action act = () => _ = xps.BeginPage(200f, 200f);

        // Assert
        Assert.ThrowsException<InvalidOperationException>(act);
    }

    /// <summary>驗證呼叫 Close 後再次呼叫 BeginPage 應拋出 ObjectDisposedException。</summary>
    [TestMethod]
    public void Given_ClosedWriter_When_BeginPageCalled_Then_ThrowsObjectDisposedException()
    {
        // Arrange
        using var ms = new MemoryStream();
        using var xps = new XpsDocumentWriter(ms);
        xps.Close();

        // Act
        Action act = () => _ = xps.BeginPage(200f, 200f);

        // Assert
        Assert.ThrowsException<ObjectDisposedException>(act);
    }

    /// <summary>驗證呼叫 Dispose 後再次呼叫 BeginPage 應拋出 ObjectDisposedException。</summary>
    [TestMethod]
    public void Given_DisposedWriter_When_BeginPageCalled_Then_ThrowsObjectDisposedException()
    {
        // Arrange
        using var ms = new MemoryStream();
        var xps = new XpsDocumentWriter(ms);
        xps.Dispose();

        // Act
        Action act = () => _ = xps.BeginPage(200f, 200f);

        // Assert
        Assert.ThrowsException<ObjectDisposedException>(act);
    }

    /// <summary>驗證 BeginPage 傳入非正值寬度時應拋出 ArgumentOutOfRangeException。</summary>
    [TestMethod]
    public void Given_NonPositiveWidth_When_BeginPageCalled_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        using var ms = new MemoryStream();
        using var xps = new XpsDocumentWriter(ms);

        // Act
        Action act = () => _ = xps.BeginPage(0f, 200f);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>驗證 BeginPage 傳入非有限值高度時應拋出 ArgumentOutOfRangeException。</summary>
    [TestMethod]
    public void Given_InfiniteHeight_When_BeginPageCalled_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        using var ms = new MemoryStream();
        using var xps = new XpsDocumentWriter(ms);

        // Act
        Action act = () => _ = xps.BeginPage(200f, float.PositiveInfinity);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>驗證 BeginPage 傳入 NaN 寬度時應拋出 ArgumentOutOfRangeException。</summary>
    [TestMethod]
    public void Given_NaNWidth_When_BeginPageCalled_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        using var ms = new MemoryStream();
        using var xps = new XpsDocumentWriter(ms);

        // Act
        Action act = () => _ = xps.BeginPage(float.NaN, 200f);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>驗證多頁 XPS 文件會產生合法 XML、[Content_Types].xml 全副檔名與 core.xml 中繼資料。</summary>
    [TestMethod]
    public void Given_MultiPageDocumentWithMetadata_When_Closed_Then_WritesValidPackageAndCoreProperties()
    {
        // Arrange
        var meta = new DocumentMetadata("Title & <XPS>", "Morion Author", "XPS Subject", "Morion Creator");
        using var ms = new MemoryStream();

        // Act
        using (var xps = new XpsDocumentWriter(ms, meta))
        {
            using (FrameCanvas p1 = xps.BeginPage(300f, 200f))
            {
                p1.Clear(Color.White);
                p1.FillRect(new RectF(10f, 10f, 50f, 40f), Brush.Solid(Color.Rgb(255, 0, 0)));
            }
            using (FrameCanvas p2 = xps.BeginPage(400f, 250f))
            {
                p2.StrokeRect(new RectF(5f, 5f, 80f, 60f), new Stroke(Color.Black, 2f));
            }
        }
        Dictionary<string, XDocument> parts = ParseAllXmlParts(ms.ToArray());

        // Assert
        Assert.IsTrue(parts.ContainsKey("Documents/1/Pages/1.fpage"));
        Assert.IsTrue(parts.ContainsKey("Documents/1/Pages/2.fpage"));
        Assert.AreEqual(2, parts["Documents/1/FixedDocument.fdoc"].Descendants(XpsNs + "PageContent").Count());
        XDocument core = parts["docProps/core.xml"];
        Assert.AreEqual("Title & <XPS>", core.Descendants(DcNs + "title").Single().Value);
        Assert.AreEqual("Morion Author", core.Descendants(DcNs + "creator").Single().Value);
        Assert.AreEqual("XPS Subject", core.Descendants(DcNs + "subject").Single().Value);
        Assert.AreEqual("Morion Creator", core.Descendants(CpNs + "lastModifiedBy").Single().Value);
        string[] exts = parts["[Content_Types].xml"].Descendants(CtNs + "Default").Select(e => (string)e.Attribute("Extension")!).ToArray();
        CollectionAssert.IsSubsetOf(ExpectedContentTypeExtensions, exts);
    }

    /// <summary>驗證巢狀 Transform、Opacity、Clip、ClipRoundRect、ClipPath 與 SaveLayer 正確輸出 Canvas 堆疊。</summary>
    [TestMethod]
    public void Given_NestedStateScopes_When_ExportedToXps_Then_EmitsBalancedCanvasElements()
    {
        // Arrange
        var clipPath = new VectorPath();
        clipPath.AddOval(new RectF(0f, 0f, 100f, 100f));

        // Act
        Dictionary<string, XDocument> parts = ExportSinglePage((ref FrameCanvas c) =>
        {
            using FrameCanvas.TransformScope _ = c.Translate(10f, 20f);
            using FrameCanvas.OpacityScope __ = c.Opacity(0.5f);
            using FrameCanvas.ClipScope ___ = c.Clip(new RectF(0f, 0f, 120f, 120f));
            using FrameCanvas.ClipScope ____ = c.ClipRoundRect(new RoundRect(new RectF(5f, 5f, 90f, 90f), 8f));
            using FrameCanvas.ClipScope _____ = c.ClipPath(clipPath);
            using FrameCanvas.LayerScope ______ = c.SaveLayer(new RectF(0f, 0f, 80f, 80f), new LayerPaint { Opacity = 0.8f });
            c.FillRect(new RectF(10f, 10f, 30f, 30f), Brush.Solid(Color.Rgb(0, 0, 255)));
        });
        List<XElement> canvases = parts["Documents/1/Pages/1.fpage"].Descendants(XpsNs + "Canvas").ToList();

        // Assert
        Assert.AreEqual(6, canvases.Count);
        Assert.IsNotNull(canvases[0].Attribute("RenderTransform"));
        Assert.AreEqual("0.5", (string?)canvases[1].Attribute("Opacity"));
        Assert.IsNotNull(canvases[2].Attribute("Clip"));
        StringAssert.Contains((string)canvases[3].Attribute("Clip")!, "C");
        StringAssert.Contains((string)canvases[4].Attribute("Clip")!, "F1");
        Assert.AreEqual("0.8", (string?)canvases[5].Attribute("Opacity"));
    }

    /// <summary>驗證 Difference 裁切模式應產生 F0 反向裁切複合幾何。</summary>
    [TestMethod]
    public void Given_DifferenceClipOperation_When_ExportedToXps_Then_EmitsEvenOddCompoundClip()
    {
        // Arrange
        var rect = new RectF(20f, 20f, 60f, 60f);

        // Act
        Dictionary<string, XDocument> parts = ExportSinglePage((ref FrameCanvas c) =>
        {
            using FrameCanvas.ClipScope _ = c.Clip(rect, ClipOperation.Difference);
            c.FillRect(new RectF(0f, 0f, 200f, 200f), Brush.Solid(Color.Rgb(255, 0, 0)));
        });
        string clip = (string)parts["Documents/1/Pages/1.fpage"].Descendants(XpsNs + "Canvas").Single().Attribute("Clip")!;

        // Assert
        StringAssert.StartsWith(clip, "F0 M0,0");
        StringAssert.Contains(clip, "M20,20");
    }

    /// <summary>驗證 FillRoundRect 與 StrokeRoundRect 輸出真正曲線貝茲指令而非純矩形。</summary>
    [TestMethod]
    public void Given_RoundRectPrimitives_When_ExportedToXps_Then_EmitsCubicBezierCorners()
    {
        // Arrange
        var rect = new RectF(10f, 10f, 100f, 60f);

        // Act
        Dictionary<string, XDocument> parts = ExportSinglePage((ref FrameCanvas c) =>
        {
            c.FillRoundRect(rect, 12f, Brush.Solid(Color.Rgb(20, 120, 220)));
            c.StrokeRoundRect(rect, 12f, new Stroke(Color.Black, 2f));
        });
        List<XElement> paths = parts["Documents/1/Pages/1.fpage"].Descendants(XpsNs + "Path").ToList();

        // Assert
        Assert.AreEqual(2, paths.Count);
        StringAssert.Contains((string)paths[0].Attribute("Data")!, "C");
        StringAssert.Contains((string)paths[1].Attribute("Data")!, "C");
        Assert.AreEqual("#FF1478DC", (string?)paths[0].Attribute("Fill"));
        Assert.AreEqual("2", (string?)paths[1].Attribute("StrokeThickness"));
    }

    /// <summary>驗證 DrawRoundRect、DrawDRRect、FillEllipse、StrokeEllipse 與 DrawArc 輸出真實向量幾何。</summary>
    [TestMethod]
    public void Given_AdvancedShapes_When_ExportedToXps_Then_EmitsCurvedVectorPaths()
    {
        // Arrange
        var outer = new RoundRect(new RectF(10f, 10f, 100f, 80f), 14f);
        var inner = new RoundRect(new RectF(25f, 25f, 70f, 50f), 8f);
        var oval = new RectF(120f, 10f, 60f, 40f);
        var paint = new Paint { Color = Color.Rgb(0, 160, 80), Antialias = true };

        // Act
        Dictionary<string, XDocument> parts = ExportSinglePage((ref FrameCanvas c) =>
        {
            c.DrawRoundRect(in outer, paint);
            c.DrawDRRect(in outer, in inner, paint);
            c.FillEllipse(oval, Brush.Solid(Color.Rgb(255, 0, 0)));
            c.StrokeEllipse(oval, new Stroke(Color.Black, 1.5f));
            c.DrawArc(oval, 0f, 135f, useCenter: true, paint);
        });
        List<string> datas = parts["Documents/1/Pages/1.fpage"].Descendants(XpsNs + "Path").Select(p => (string)p.Attribute("Data")!).ToList();

        // Assert
        Assert.AreEqual(5, datas.Count);
        StringAssert.Contains(datas[0], "C");
        StringAssert.StartsWith(datas[1], "F0 ");
        StringAssert.Contains(datas[2], "C");
        StringAssert.Contains(datas[3], "C");
        StringAssert.Contains(datas[4], "Z");
    }

    /// <summary>驗證 StrokeCap.Butt 對應 OpenXPS StrokeStartLineCap 為 Flat（Switch 分支 1）。</summary>
    [TestMethod]
    public void Given_ButtStrokeCap_When_DrawingLine_Then_EmitsFlatLineCap()
    {
        // Arrange
        var stroke = new Stroke(Color.Black, 4f, StrokeCap.Butt);

        // Act
        Dictionary<string, XDocument> parts = ExportSinglePage((ref FrameCanvas c) =>
            c.DrawLine(new PointF(10f, 10f), new PointF(90f, 10f), stroke));
        XElement path = parts["Documents/1/Pages/1.fpage"].Descendants(XpsNs + "Path").Single();

        // Assert
        Assert.AreEqual("Flat", (string?)path.Attribute("StrokeStartLineCap"));
        Assert.AreEqual("Flat", (string?)path.Attribute("StrokeEndLineCap"));
    }

    /// <summary>驗證 StrokeCap.Round 對應 OpenXPS StrokeStartLineCap 為 Round（Switch 分支 2）。</summary>
    [TestMethod]
    public void Given_RoundStrokeCap_When_DrawingLine_Then_EmitsRoundLineCap()
    {
        // Arrange
        var stroke = new Stroke(Color.Black, 4f, StrokeCap.Round);

        // Act
        Dictionary<string, XDocument> parts = ExportSinglePage((ref FrameCanvas c) =>
            c.DrawLine(new PointF(10f, 10f), new PointF(90f, 10f), stroke));
        XElement path = parts["Documents/1/Pages/1.fpage"].Descendants(XpsNs + "Path").Single();

        // Assert
        Assert.AreEqual("Round", (string?)path.Attribute("StrokeStartLineCap"));
    }

    /// <summary>驗證 StrokeCap.Square 對應 OpenXPS StrokeStartLineCap 為 Square（Switch 分支 3）。</summary>
    [TestMethod]
    public void Given_SquareStrokeCap_When_DrawingLine_Then_EmitsSquareLineCap()
    {
        // Arrange
        var stroke = new Stroke(Color.Black, 4f, StrokeCap.Square);

        // Act
        Dictionary<string, XDocument> parts = ExportSinglePage((ref FrameCanvas c) =>
            c.DrawLine(new PointF(10f, 10f), new PointF(90f, 10f), stroke));
        XElement path = parts["Documents/1/Pages/1.fpage"].Descendants(XpsNs + "Path").Single();

        // Assert
        Assert.AreEqual("Square", (string?)path.Attribute("StrokeStartLineCap"));
    }

    /// <summary>驗證 StrokeJoin.Bevel 對應 OpenXPS StrokeLineJoin 為 Bevel，且含虛線陣列。</summary>
    [TestMethod]
    public void Given_BevelJoinAndDashedPolyline_When_ExportedToXps_Then_EmitsBevelAndDashArray()
    {
        // Arrange
        var stroke = new Stroke(Color.Black, 2f, StrokeCap.Butt, StrokeJoin.Bevel, IsDashed: true, DashLength: 6f, GapLength: 4f, MiterLimit: 8f);
        PointF[] pts = [new(10f, 10f), new(50f, 40f), new(90f, 10f)];

        // Act
        Dictionary<string, XDocument> parts = ExportSinglePage((ref FrameCanvas c) =>
        {
            c.DrawPolyline(stroke, pts);
            c.FillPolygon(Brush.Solid(Color.Rgb(255, 200, 0)), pts);
        });
        List<XElement> paths = parts["Documents/1/Pages/1.fpage"].Descendants(XpsNs + "Path").ToList();

        // Assert
        Assert.AreEqual("Bevel", (string?)paths[0].Attribute("StrokeLineJoin"));
        Assert.AreEqual("8", (string?)paths[0].Attribute("StrokeMiterLimit"));
        Assert.AreEqual("3 2", (string?)paths[0].Attribute("StrokeDashArray"));
        StringAssert.EndsWith((string)paths[1].Attribute("Data")!, "Z");
    }

    /// <summary>驗證 DrawPoints 在 PointMode.Points 模式下輸出填充圓點路徑（Switch 分支 1）。</summary>
    [TestMethod]
    public void Given_PointModePoints_When_DrawPoints_Then_EmitsFilledCirclesPath()
    {
        // Arrange
        var paint = new Paint { Color = Color.Rgb(255, 0, 0), StrokeWidth = 6f };
        PointF[] pts = [new(20f, 20f), new(50f, 50f)];

        // Act
        Dictionary<string, XDocument> parts = ExportSinglePage((ref FrameCanvas c) =>
            c.DrawPoints(PointMode.Points, pts, paint));
        XElement path = parts["Documents/1/Pages/1.fpage"].Descendants(XpsNs + "Path").Single();

        // Assert
        Assert.IsNotNull(path.Attribute("Fill"));
        StringAssert.Contains((string)path.Attribute("Data")!, "C");
    }

    /// <summary>驗證 DrawPoints 在 PointMode.Lines 模式下輸出配對線段描邊路徑（Switch 分支 2）。</summary>
    [TestMethod]
    public void Given_PointModeLines_When_DrawPoints_Then_EmitsStrokedLineSegmentsPath()
    {
        // Arrange
        var paint = new Paint { Color = Color.Rgb(0, 0, 255), StrokeWidth = 2f };
        PointF[] pts = [new(10f, 10f), new(40f, 40f), new(60f, 10f), new(90f, 40f)];

        // Act
        Dictionary<string, XDocument> parts = ExportSinglePage((ref FrameCanvas c) =>
            c.DrawPoints(PointMode.Lines, pts, paint));
        XElement path = parts["Documents/1/Pages/1.fpage"].Descendants(XpsNs + "Path").Single();

        // Assert
        Assert.IsNotNull(path.Attribute("Stroke"));
        StringAssert.Contains((string)path.Attribute("Data")!, "M60,10 L90,40");
    }

    /// <summary>驗證 DrawPoints 在 PointMode.Polygon 模式下輸出連續折線描邊路徑（Switch 分支 3）。</summary>
    [TestMethod]
    public void Given_PointModePolygon_When_DrawPoints_Then_EmitsStrokedPolylinePath()
    {
        // Arrange
        var paint = new Paint { Color = Color.Rgb(0, 128, 0), StrokeWidth = 2f };
        PointF[] pts = [new(10f, 10f), new(50f, 20f), new(30f, 60f)];

        // Act
        Dictionary<string, XDocument> parts = ExportSinglePage((ref FrameCanvas c) =>
            c.DrawPoints(PointMode.Polygon, pts, paint));
        XElement path = parts["Documents/1/Pages/1.fpage"].Descendants(XpsNs + "Path").Single();

        // Assert
        Assert.IsNotNull(path.Attribute("Stroke"));
        Assert.AreEqual("M10,10 L50,20 L30,60", (string?)path.Attribute("Data"));
    }

    /// <summary>驗證 FillLinearGradient 輸出原生 LinearGradientBrush 與所有 GradientStop 色標。</summary>
    [TestMethod]
    public void Given_LinearGradientFill_When_ExportedToXps_Then_EmitsLinearGradientBrushWithStops()
    {
        // Arrange
        GradientStop[] stops = [new(0f, Color.Rgb(255, 0, 0)), new(0.5f, Color.Rgb(0, 255, 0)), new(1f, Color.Rgb(0, 0, 255))];

        // Act
        Dictionary<string, XDocument> parts = ExportSinglePage((ref FrameCanvas c) =>
            c.FillLinearGradient(new RectF(10f, 10f, 180f, 80f), 0f, 6f, stops));
        XElement brush = parts["Documents/1/Pages/1.fpage"].Descendants(XpsNs + "LinearGradientBrush").Single();
        List<XElement> stopEls = brush.Descendants(XpsNs + "GradientStop").ToList();

        // Assert
        Assert.AreEqual("Absolute", (string?)brush.Attribute("MappingMode"));
        Assert.AreEqual(3, stopEls.Count);
        Assert.AreEqual("#FFFF0000", (string?)stopEls[0].Attribute("Color"));
        Assert.AreEqual("0.5", (string?)stopEls[1].Attribute("Offset"));
        Assert.AreEqual("#FF0000FF", (string?)stopEls[2].Attribute("Color"));
    }

    /// <summary>驗證 FillRadialGradient 輸出原生 RadialGradientBrush、中心點與半徑。</summary>
    [TestMethod]
    public void Given_RadialGradientFill_When_ExportedToXps_Then_EmitsRadialGradientBrushWithGeometry()
    {
        // Arrange
        GradientStop[] stops = [new(0f, Color.White), new(1f, Color.Black)];

        // Act
        Dictionary<string, XDocument> parts = ExportSinglePage((ref FrameCanvas c) =>
            c.FillRadialGradient(new RectF(0f, 0f, 100f, 100f), new PointF(0.4f, 0.6f), 0.5f, 0f, stops));
        XElement brush = parts["Documents/1/Pages/1.fpage"].Descendants(XpsNs + "RadialGradientBrush").Single();

        // Assert
        Assert.AreEqual("40,60", (string?)brush.Attribute("Center"));
        Assert.AreEqual("40,60", (string?)brush.Attribute("GradientOrigin"));
        Assert.AreEqual("50", (string?)brush.Attribute("RadiusX"));
        Assert.AreEqual("50", (string?)brush.Attribute("RadiusY"));
        Assert.AreEqual(2, brush.Descendants(XpsNs + "GradientStop").Count());
    }

    /// <summary>驗證 DrawPath 在 EvenOdd 填充規則下輸出 F0 前綴。</summary>
    [TestMethod]
    public void Given_EvenOddVectorPath_When_DrawPath_Then_EmitsF0FillRule()
    {
        // Arrange
        var vp = new VectorPath { FillType = PathFillType.EvenOdd };
        vp.AddRect(new RectF(0f, 0f, 80f, 80f));
        vp.AddRect(new RectF(20f, 20f, 40f, 40f));
        var paint = new Paint { Color = Color.Rgb(10, 20, 30) };

        // Act
        Dictionary<string, XDocument> parts = ExportSinglePage((ref FrameCanvas c) => c.DrawPath(vp, paint));
        string data = (string)parts["Documents/1/Pages/1.fpage"].Descendants(XpsNs + "Path").Single().Attribute("Data")!;

        // Assert
        StringAssert.StartsWith(data, "F0 ");
    }

    /// <summary>驗證 DrawPath 在 Winding 填充規則下輸出 F1 前綴。</summary>
    [TestMethod]
    public void Given_WindingVectorPath_When_DrawPath_Then_EmitsF1FillRule()
    {
        // Arrange
        var vp = new VectorPath { FillType = PathFillType.Winding };
        vp.AddRect(new RectF(0f, 0f, 80f, 80f));
        var paint = new Paint { Color = Color.Rgb(10, 20, 30) };

        // Act
        Dictionary<string, XDocument> parts = ExportSinglePage((ref FrameCanvas c) => c.DrawPath(vp, paint));
        string data = (string)parts["Documents/1/Pages/1.fpage"].Descendants(XpsNs + "Path").Single().Attribute("Data")!;

        // Assert
        StringAssert.StartsWith(data, "F1 ");
    }

    /// <summary>驗證 StrokeJoin.Miter 對應 OpenXPS StrokeLineJoin 為 Miter（Switch 分支 1）。</summary>
    [TestMethod]
    public void Given_MiterStrokeJoin_When_DrawingPolyline_Then_EmitsMiterLineJoin()
    {
        // Arrange
        var stroke = new Stroke(Color.Black, 3f, StrokeCap.Butt, StrokeJoin.Miter);
        PointF[] pts = [new(10f, 10f), new(50f, 40f), new(90f, 10f)];

        // Act
        Dictionary<string, XDocument> parts = ExportSinglePage((ref FrameCanvas c) => c.DrawPolyline(stroke, pts));
        XElement path = parts["Documents/1/Pages/1.fpage"].Descendants(XpsNs + "Path").Single();

        // Assert
        Assert.AreEqual("Miter", (string?)path.Attribute("StrokeLineJoin"));
    }

    /// <summary>驗證 StrokeJoin.Round 對應 OpenXPS StrokeLineJoin 為 Round（Switch 分支 2）。</summary>
    [TestMethod]
    public void Given_RoundStrokeJoin_When_DrawingPolyline_Then_EmitsRoundLineJoin()
    {
        // Arrange
        var stroke = new Stroke(Color.Black, 3f, StrokeCap.Butt, StrokeJoin.Round);
        PointF[] pts = [new(10f, 10f), new(50f, 40f), new(90f, 10f)];

        // Act
        Dictionary<string, XDocument> parts = ExportSinglePage((ref FrameCanvas c) => c.DrawPolyline(stroke, pts));
        XElement path = parts["Documents/1/Pages/1.fpage"].Descendants(XpsNs + "Path").Single();

        // Assert
        Assert.AreEqual("Round", (string?)path.Attribute("StrokeLineJoin"));
    }

    /// <summary>驗證 TwoPointConicalGradientShader 與 TileMode.Clamp 輸出 RadialGradientBrush 與 Pad。</summary>
    [TestMethod]
    public void Given_ConicalClampShader_When_DrawPath_Then_EmitsRadialGradientWithPadSpread()
    {
        // Arrange
        var vp = new VectorPath();
        vp.AddRect(new RectF(10f, 10f, 100f, 100f));
        var paint = new Paint
        {
            Shader = new TwoPointConicalGradientShader(new PointF(40f, 40f), 5f, new PointF(60f, 60f), 45f, [new(0f, Color.White), new(1f, Color.Black)], TileMode.Clamp)
        };

        // Act
        Dictionary<string, XDocument> parts = ExportSinglePage((ref FrameCanvas c) => c.DrawPath(vp, paint));
        XElement brush = parts["Documents/1/Pages/1.fpage"].Descendants(XpsNs + "RadialGradientBrush").Single();

        // Assert
        Assert.AreEqual("Pad", (string?)brush.Attribute("SpreadMethod"));
        Assert.AreEqual("40,40", (string?)brush.Attribute("GradientOrigin"));
        Assert.AreEqual("60,60", (string?)brush.Attribute("Center"));
    }

    /// <summary>驗證 ImagePatternShader 輸出 Tile ImageBrush 並將 PNG 註冊至 .fpage.rels。</summary>
    [TestMethod]
    public void Given_ImagePatternShader_When_DrawPath_Then_EmitsTiledImageBrushAndRels()
    {
        // Arrange
        byte[] pixels = new byte[2 * 2 * 4];
        pixels[1] = 255;
        pixels[3] = 255;
        var img = new RgbaImage(2, 2, pixels);
        var vp = new VectorPath();
        vp.AddRect(new RectF(0f, 0f, 80f, 80f));
        var paint = new Paint { Shader = new ImagePatternShader(img, TileMode.Repeat, TileMode.Repeat, SamplingOptions.Nearest) };

        // Act
        Dictionary<string, XDocument> parts = ExportSinglePage((ref FrameCanvas c) => c.DrawPath(vp, paint));
        XElement brush = parts["Documents/1/Pages/1.fpage"].Descendants(XpsNs + "ImageBrush").Single();

        // Assert
        Assert.AreEqual("Tile", (string?)brush.Attribute("TileMode"));
        Assert.AreEqual("/Resources/Images/img_1.png", (string?)brush.Attribute("ImageSource"));
        Assert.IsTrue(parts.ContainsKey("Documents/1/Pages/_rels/1.fpage.rels"));
    }

    /// <summary>驗證 DrawRegion 與 ClipRegion 正確輸出多矩形向量路徑與裁切。</summary>
    [TestMethod]
    public void Given_MultiRectRegion_When_ClipRegionAndDrawRegion_Then_EmitsRegionClipAndFill()
    {
        // Arrange
        var region = new Region(new RectI(10, 10, 30, 30));
        region.Op(new RectI(50, 50, 30, 30), RegionOp.Union);
        var paint = new Paint { Color = Color.Rgb(80, 140, 200) };

        // Act
        Dictionary<string, XDocument> parts = ExportSinglePage((ref FrameCanvas c) =>
        {
            using FrameCanvas.ClipScope _ = c.ClipRegion(region);
            c.DrawRegion(region, paint);
        });
        XElement canvas = parts["Documents/1/Pages/1.fpage"].Descendants(XpsNs + "Canvas").Single();
        XElement path = parts["Documents/1/Pages/1.fpage"].Descendants(XpsNs + "Path").Single();

        // Assert
        StringAssert.Contains((string)canvas.Attribute("Clip")!, "M10,10");
        StringAssert.Contains((string)path.Attribute("Data")!, "M50,50");
    }

    /// <summary>驗證 DrawSvgPath 填滿模式輸出 Fill 屬性而非 Stroke。</summary>
    [TestMethod]
    public void Given_FilledSvgPath_When_DrawSvgPath_Then_EmitsFillAttribute()
    {
        // Arrange
        const string svgD = "M0 0 L10 0 L10 10 Z";

        // Act
        Dictionary<string, XDocument> parts = ExportSinglePage((ref FrameCanvas c) =>
            c.DrawSvgPath(svgD, new RectF(10f, 10f, 40f, 40f), 10f, 10f, Color.Rgb(200, 50, 50)));
        XElement path = parts["Documents/1/Pages/1.fpage"].Descendants(XpsNs + "Path").Single();

        // Assert
        Assert.AreEqual("#FFC83232", (string?)path.Attribute("Fill"));
        Assert.IsNull(path.Attribute("Stroke"));
    }

    /// <summary>驗證 DrawPath 搭配二次貝茲、圓錐曲線、DashPathEffect 與 LinearGradientShader 正確序列化。</summary>
    [TestMethod]
    public void Given_PathWithQuadConicAndShaderStroke_When_DrawPath_Then_EmitsCubicDashAndGradientStroke()
    {
        // Arrange
        var vp = new VectorPath();
        vp.MoveTo(10f, 10f);
        vp.QuadTo(50f, 0f, 90f, 20f);
        vp.ConicTo(110f, 60f, 70f, 80f, 0.70710678f);
        var paint = new Paint
        {
            IsStroke = true,
            StrokeWidth = 2f,
            StrokeCap = StrokeCap.Round,
            StrokeJoin = StrokeJoin.Round,
            MiterLimit = 6f,
            PathEffect = PathEffect.CreateDash([4f, 2f], phase: 1f),
            Shader = new LinearGradientShader(new PointF(0f, 0f), new PointF(100f, 100f), [new(0f, Color.Rgb(255, 0, 0)), new(1f, Color.Rgb(0, 0, 255))], TileMode.Repeat)
        };

        // Act
        Dictionary<string, XDocument> parts = ExportSinglePage((ref FrameCanvas c) => c.DrawPath(vp, paint));
        XElement path = parts["Documents/1/Pages/1.fpage"].Descendants(XpsNs + "Path").Single();
        XElement brush = path.Descendants(XpsNs + "LinearGradientBrush").Single();

        // Assert
        StringAssert.Contains((string)path.Attribute("Data")!, "Q");
        StringAssert.Contains((string)path.Attribute("Data")!, "C");
        Assert.AreEqual("2 1", (string?)path.Attribute("StrokeDashArray"));
        Assert.AreEqual("0.5", (string?)path.Attribute("StrokeDashOffset"));
        Assert.AreEqual("Repeat", (string?)brush.Attribute("SpreadMethod"));
    }

    /// <summary>驗證 RadialGradientShader 搭配 TileMode.Mirror 對應 SpreadMethod 為 Reflect。</summary>
    [TestMethod]
    public void Given_MirrorRadialShader_When_DrawPath_Then_EmitsReflectSpreadMethod()
    {
        // Arrange
        var vp = new VectorPath();
        vp.AddRect(new RectF(10f, 10f, 100f, 100f));
        var paint = new Paint
        {
            Shader = new RadialGradientShader(new PointF(50f, 50f), 40f, [new(0f, Color.Rgb(255, 255, 0)), new(1f, Color.Rgb(128, 0, 128))], TileMode.Mirror)
        };

        // Act
        Dictionary<string, XDocument> parts = ExportSinglePage((ref FrameCanvas c) => c.DrawPath(vp, paint));
        XElement brush = parts["Documents/1/Pages/1.fpage"].Descendants(XpsNs + "RadialGradientBrush").Single();

        // Assert
        Assert.AreEqual("Reflect", (string?)brush.Attribute("SpreadMethod"));
    }

    /// <summary>驗證 DrawSvgPath 支援填滿與描邊模式。</summary>
    [TestMethod]
    public void Given_SvgPathData_When_DrawSvgPath_Then_EmitsScaledVectorPath()
    {
        // Arrange
        const string svgD = "M0 0 L10 0 L5 10 Z";

        // Act
        Dictionary<string, XDocument> parts = ExportSinglePage((ref FrameCanvas c) =>
            c.DrawSvgPath(svgD, new RectF(20f, 30f, 50f, 50f), 10f, 10f, Color.Rgb(12, 34, 56), strokeWidth: 2f));
        XElement path = parts["Documents/1/Pages/1.fpage"].Descendants(XpsNs + "Path").Single();

        // Assert
        StringAssert.Contains((string)path.Attribute("Data")!, "M20,30");
        Assert.AreEqual("#FF0C2238", (string?)path.Attribute("Stroke"));
        Assert.AreEqual("2", (string?)path.Attribute("StrokeThickness"));
    }

    /// <summary>驗證 DrawImage 與 DrawImageSampling 對相同 RgbaImage 執行去重嵌入並寫入 .fpage.rels 關聯。</summary>
    [TestMethod]
    public void Given_SameImageDrawnTwice_When_ExportedToXps_Then_DeduplicatesPngPartAndPageRels()
    {
        // Arrange
        byte[] pixels = new byte[2 * 2 * 4];
        pixels[0] = 255;
        pixels[3] = 255;
        var img = new RgbaImage(2, 2, pixels);

        // Act
        using var ms = new MemoryStream();
        using (var xps = new XpsDocumentWriter(ms))
        {
            using FrameCanvas c = xps.BeginPage(200f, 200f);
            c.DrawImage(img, new RectF(0f, 0f, 50f, 50f), flipHorizontal: true);
            c.DrawImage(img, new RectF(60f, 0f, 50f, 50f), new RectF(0f, 0f, 2f, 2f), SamplingOptions.Nearest);
        }
        using var zip = new ZipArchive(new MemoryStream(ms.ToArray()), ZipArchiveMode.Read);
        List<ZipArchiveEntry> pngEntries = zip.Entries.Where(e => e.FullName.EndsWith(".png", StringComparison.Ordinal)).ToList();
        Dictionary<string, XDocument> parts = ParseAllXmlParts(ms.ToArray());
        List<XElement> rels = parts["Documents/1/Pages/_rels/1.fpage.rels"].Descendants(RelsNs + "Relationship").ToList();

        // Assert
        Assert.AreEqual(1, pngEntries.Count);
        Assert.AreEqual("Resources/Images/img_1.png", pngEntries[0].FullName);
        Assert.AreEqual(2, parts["Documents/1/Pages/1.fpage"].Descendants(XpsNs + "ImageBrush").Count());
        Assert.AreEqual(1, rels.Count);
        Assert.AreEqual("/Resources/Images/img_1.png", (string?)rels[0].Attribute("Target"));
        Assert.AreEqual("http://schemas.microsoft.com/xps/2005/06/required-resource", (string?)rels[0].Attribute("Type"));
    }

    /// <summary>驗證 DrawQrCode 輸出向量 Path 幾何與靜區背景。</summary>
    [TestMethod]
    public void Given_QrCodeMatrix_When_DrawQrCode_Then_EmitsVectorPathGeometry()
    {
        // Arrange
        QrCodeMatrix qr = QrCodeEncoder.Encode("https://morion.example");

        // Act
        Dictionary<string, XDocument> parts = ExportSinglePage((ref FrameCanvas c) =>
            c.DrawQrCode(qr, new RectF(10f, 10f, 100f, 100f), Color.Black, Color.White, quietZoneModules: 2));
        List<XElement> paths = parts["Documents/1/Pages/1.fpage"].Descendants(XpsNs + "Path").ToList();

        // Assert
        Assert.AreEqual(2, paths.Count);
        Assert.AreEqual("#FFFFFFFF", (string?)paths[0].Attribute("Fill"));
        Assert.AreEqual("#FF000000", (string?)paths[1].Attribute("Fill"));
        StringAssert.StartsWith((string)paths[1].Attribute("Data")!, "F1 M");
    }

    /// <summary>驗證無可用字型時 DrawText 應安全回退至無 FontUri 的 Glyphs 元素。</summary>
    [TestMethod]
    public void Given_NoEmbeddedOrSystemFont_When_DrawText_Then_FallsBackWithoutFontUri()
    {
        // Arrange
        using var ms = new MemoryStream();

        // Act
        using (var xps = new XpsDocumentWriter(ms, metadata: null, leaveOpen: true, embeddedFontBytes: null, autoDiscoverSystemFont: false))
        {
            using FrameCanvas c = xps.BeginPage(200f, 100f);
            c.DrawText("Fallback", new RectF(10f, 20f, 150f, 30f), new TextStyle("MissingFont", 14f, Color.Black));
        }
        Dictionary<string, XDocument> parts = ParseAllXmlParts(ms.ToArray());
        XElement glyphs = parts["Documents/1/Pages/1.fpage"].Descendants(XpsNs + "Glyphs").Single();

        // Assert
        Assert.IsNull(glyphs.Attribute("FontUri"));
        Assert.AreEqual("Fallback", (string?)glyphs.Attribute("UnicodeString"));
    }

    /// <summary>驗證有可用 TrueType 字型時 DrawText 與 DrawTextBlob 應嵌入子集 TTF 並輸出 FontUri、Indices 與 rels。</summary>
    [TestMethod]
    public void Given_AvailableTrueTypeFont_When_DrawingTextAndTextBlob_Then_EmbedsSubsetFontAndIndices()
    {
        // Arrange
        byte[]? fontBytes = TryLoadSystemTrueTypeFont();
        if (fontBytes is null) Assert.Inconclusive("No system TrueType font available.");
        var reg = new FontRegistry(discoverSystemFonts: false);
        reg.RegisterFont("TestFont", fontBytes);
        var style = new TextStyle("TestFont", 16f, Color.Black);
        TextBlob blob = new TextBlobBuilder().AddString("Blob", in style, 0f, 0f, reg).Build();
        using var ms = new MemoryStream();

        // Act
        using (var xps = new XpsDocumentWriter(ms, metadata: null, leaveOpen: true, embeddedFontBytes: fontBytes, autoDiscoverSystemFont: false))
        {
            using FrameCanvas c = xps.BeginPage(300f, 150f);
            c.DrawText("Hello", new RectF(10f, 20f, 200f, 30f), in style);
            c.DrawTextBlob(blob, new PointF(10f, 80f), new Paint { Color = Color.Rgb(0, 0, 255) });
        }
        using var zip = new ZipArchive(new MemoryStream(ms.ToArray()), ZipArchiveMode.Read);
        Dictionary<string, XDocument> parts = ParseAllXmlParts(ms.ToArray());
        List<XElement> glyphsList = parts["Documents/1/Pages/1.fpage"].Descendants(XpsNs + "Glyphs").ToList();
        ZipArchiveEntry? fontEntry = zip.GetEntry("Resources/Fonts/font_1.ttf");

        // Assert
        Assert.IsNotNull(fontEntry);
        Assert.AreEqual(2, glyphsList.Count);
        Assert.IsNotNull(glyphsList[0].Attribute("FontUri"));
        Assert.IsNotNull(glyphsList[0].Attribute("Indices"));
        Assert.IsNotNull(glyphsList[1].Attribute("FontUri"));
        Assert.IsNotNull(glyphsList[1].Attribute("Indices"));
        Assert.IsTrue(parts["Documents/1/Pages/_rels/1.fpage.rels"].Descendants(RelsNs + "Relationship")
            .Any(r => (string?)r.Attribute("Target") == "/Resources/Fonts/font_1.ttf"));
    }

    private static Dictionary<string, XDocument> ExportSinglePage(DrawPageAction draw)
    {
        using var ms = new MemoryStream();
        using (var xps = new XpsDocumentWriter(ms, metadata: null, leaveOpen: true, embeddedFontBytes: null, autoDiscoverSystemFont: false))
        {
            FrameCanvas c = xps.BeginPage(200f, 200f);
            try
            {
                draw(ref c);
            }
            finally
            {
                c.Dispose();
            }
        }
        return ParseAllXmlParts(ms.ToArray());
    }

    private static Dictionary<string, XDocument> ParseAllXmlParts(byte[] xpsBytes)
    {
        var result = new Dictionary<string, XDocument>(StringComparer.Ordinal);
        using var zip = new ZipArchive(new MemoryStream(xpsBytes), ZipArchiveMode.Read);
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            string ext = Path.GetExtension(entry.FullName);
            if (ext is ".xml" or ".rels" or ".fdseq" or ".fdoc" or ".fpage")
            {
                using Stream s = entry.Open();
                result[entry.FullName] = XDocument.Load(s);
            }
        }
        return result;
    }

    private static byte[]? TryLoadSystemTrueTypeFont()
    {
        string winFonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        string[] candidates =
        [
            Path.Combine(winFonts, "segoeui.ttf"),
            Path.Combine(winFonts, "arial.ttf"),
            "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
            "/usr/share/fonts/truetype/liberation/LiberationSans-Regular.ttf",
            "/usr/share/fonts/truetype/noto/NotoSans-Regular.ttf",
            "/usr/share/fonts/dejavu-sans-fonts/DejaVuSans.ttf",
            "/usr/share/fonts/TTF/DejaVuSans.ttf"
        ];
        string? path = candidates.FirstOrDefault(File.Exists);
        return path is not null ? File.ReadAllBytes(path) : null;
    }
}
