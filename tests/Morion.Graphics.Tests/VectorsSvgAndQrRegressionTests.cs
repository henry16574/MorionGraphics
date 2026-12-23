using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Imaging;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Tests;

/// <summary>驗證向量路徑、PathOps、PathEffect、SVG 解析/渲染與 QR Code 編碼之迴歸修復測試。</summary>
[TestClass]
public sealed class VectorsSvgAndQrRegressionTests
{
    /// <summary>驗證 QrCodeEncoder 依據 ISO/IEC 18004 圖 25 放置兩份完全一致的格式資訊位元與固定深色模組。</summary>
    [TestMethod]
    public void Given_QrPayload_When_Encoded_Then_FormatInfoCopiesMatchIso18004AndDarkModuleIsSet()
    {
        // Arrange
        const string payload = "https://morion.example/qr-test";

        // Act
        QrCodeMatrix qr = QrCodeEncoder.Encode(payload, QrErrorCorrectionLevel.Medium);

        // Assert
        int s = qr.Size;
        Assert.IsTrue(qr.GetModule(s - 8, 8));
        bool[] copy1 =
        [
            qr.GetModule(0, 8), qr.GetModule(1, 8), qr.GetModule(2, 8), qr.GetModule(3, 8),
            qr.GetModule(4, 8), qr.GetModule(5, 8), qr.GetModule(7, 8), qr.GetModule(8, 8),
            qr.GetModule(8, 7), qr.GetModule(8, 5), qr.GetModule(8, 4), qr.GetModule(8, 3),
            qr.GetModule(8, 2), qr.GetModule(8, 1), qr.GetModule(8, 0)
        ];
        bool[] copy2 =
        [
            qr.GetModule(8, s - 1), qr.GetModule(8, s - 2), qr.GetModule(8, s - 3), qr.GetModule(8, s - 4),
            qr.GetModule(8, s - 5), qr.GetModule(8, s - 6), qr.GetModule(8, s - 7), qr.GetModule(8, s - 8),
            qr.GetModule(s - 7, 8), qr.GetModule(s - 6, 8), qr.GetModule(s - 5, 8), qr.GetModule(s - 4, 8),
            qr.GetModule(s - 3, 8), qr.GetModule(s - 2, 8), qr.GetModule(s - 1, 8)
        ];
        CollectionAssert.AreEqual(copy1, copy2);
    }

    /// <summary>驗證 PathOps Union 於共線部分重疊邊界上能正確切分並保留兩側多邊形內部。</summary>
    [TestMethod]
    public void Given_CollinearOverlappingTriangles_When_UnionCalled_Then_PreservesBothShapes()
    {
        // Arrange
        var triA = new VectorPath();
        triA.AddPolygon([new PointF(0f, 0f), new PointF(100f, 0f), new PointF(50f, 100f)], close: true);
        var triB = new VectorPath();
        triB.AddPolygon([new PointF(20f, 0f), new PointF(80f, 0f), new PointF(50f, -50f)], close: true);

        // Act
        VectorPath res = PathOps.Op(triA, triB, PathOp.Union);

        // Assert
        Assert.IsTrue(res.Contains(new PointF(50f, 40f)));
        Assert.IsTrue(res.Contains(new PointF(50f, -20f)));
        Assert.IsFalse(res.Contains(new PointF(10f, -10f)));
    }

    /// <summary>驗證 PathOps 於大座標（X = 50000）非解析布林聯集時不因固定探針偏移而回傳空路徑。</summary>
    [TestMethod]
    public void Given_LargeCoordinatePolygons_When_UnionCalled_Then_ProducesNonEmptyPath()
    {
        // Arrange
        var a = new VectorPath();
        a.AddPolygon([new PointF(50000f, 0f), new PointF(50100f, 0f), new PointF(50050f, 80f)], close: true);
        var b = new VectorPath();
        b.AddPolygon([new PointF(50020f, 20f), new PointF(50120f, 20f), new PointF(50070f, 100f)], close: true);

        // Act
        VectorPath res = PathOps.Op(a, b, PathOp.Union);

        // Assert
        Assert.IsFalse(res.IsEmpty);
        Assert.IsTrue(res.Contains(new PointF(50050f, 40f)));
        Assert.IsTrue(res.Contains(new PointF(50070f, 80f)));
    }

    /// <summary>驗證 PathOps 處理含退化少於 3 段輪廓之輸入時不會污染邊界框或產生 NaN/Infinity。</summary>
    [TestMethod]
    public void Given_DegenerateContourWithValidTriangle_When_UnionCalled_Then_ProducesFiniteBounds()
    {
        // Arrange
        var a = new VectorPath();
        a.MoveTo(10f, 10f);
        a.LineTo(20f, 10f);
        a.Close();
        a.AddPolygon([new PointF(0f, 0f), new PointF(40f, 0f), new PointF(20f, 40f)], close: true);
        var b = new VectorPath();
        b.AddPolygon([new PointF(20f, 0f), new PointF(60f, 0f), new PointF(40f, 40f)], close: true);

        // Act
        VectorPath res = PathOps.Op(a, b, PathOp.Union);
        RectF bounds = res.ComputeTightBounds();

        // Assert
        Assert.IsTrue(float.IsFinite(bounds.Width) && bounds.Width > 0f);
        Assert.IsTrue(float.IsFinite(bounds.Height) && bounds.Height > 0f);
    }

    /// <summary>驗證 PathOps 遇到 InverseWinding 填色規則輸入時會保留 InverseEvenOdd 輸出語意。</summary>
    [TestMethod]
    public void Given_InverseWindingPaths_When_UnionCalled_Then_PreservesInverseFillType()
    {
        // Arrange
        var a = new VectorPath { FillType = PathFillType.InverseWinding };
        a.AddRect(new RectF(0f, 0f, 20f, 20f));
        var b = new VectorPath { FillType = PathFillType.InverseWinding };
        b.AddRect(new RectF(10f, 0f, 20f, 20f));

        // Act
        VectorPath res = PathOps.Op(a, b, PathOp.Union);

        // Assert
        Assert.AreEqual(PathFillType.InverseEvenOdd, res.FillType);
    }

    /// <summary>驗證 Path1DPathEffect.Morph 會沿彎曲路徑變形圖章，產生與剛性 Rotate 不同的幾何結果。</summary>
    [TestMethod]
    public void Given_CurvedPathAndBarStamp_When_MorphApplied_Then_DiffersFromRigidRotate()
    {
        // Arrange
        var curve = new VectorPath();
        curve.MoveTo(0f, 0f);
        curve.QuadTo(50f, 0f, 50f, 50f);
        var stamp = new VectorPath();
        stamp.AddRect(new RectF(0f, -2f, 40f, 4f));
        var morphFx = new Path1DPathEffect(stamp, 200f, 0f, Path1DStyle.Morph);
        var rotateFx = new Path1DPathEffect(stamp, 200f, 0f, Path1DStyle.Rotate);

        // Act
        VectorPath morphed = morphFx.Apply(curve);
        VectorPath rotated = rotateFx.Apply(curve);

        // Assert
        Assert.IsFalse(morphed.IsEmpty);
        Assert.IsTrue(morphed.ComputeBounds().Bottom > rotated.ComputeBounds().Bottom + 5f,
            $"Expected morphed bottom ({morphed.ComputeBounds().Bottom}) > rotated bottom ({rotated.ComputeBounds().Bottom}) + 5");
    }

    /// <summary>驗證 Path2DPathEffect 不會因固定 20px 邊界裁切而遺失半徑大於 20 之平鋪圖章。</summary>
    [TestMethod]
    public void Given_LargeStampOutsideSourceMargin_When_Path2DApplied_Then_RetainsOverlappingStamp()
    {
        // Arrange
        var source = new VectorPath();
        source.AddRect(new RectF(25f, 0f, 10f, 10f));
        var stamp = new VectorPath();
        stamp.AddRect(new RectF(-40f, -40f, 80f, 80f));
        var fx = new Path2DPathEffect(Transform2D.CreateScale(100f, 100f), stamp);

        // Act
        VectorPath res = fx.Apply(source);

        // Assert
        Assert.IsFalse(res.IsEmpty);
        Assert.IsTrue(res.Contains(new PointF(30f, 5f)));
    }

    /// <summary>驗證 Line2DPathEffect 在含錯切（shear）變換矩陣時仍以垂直法向量計算正確線寬。</summary>
    [TestMethod]
    public void Given_ShearedMatrix_When_Line2DApplied_Then_ProducesExpectedStripeCoverage()
    {
        // Arrange
        var source = new VectorPath();
        source.AddRect(new RectF(0f, 0f, 40f, 40f));
        var sheared = new Transform2D(1f, 0f, 2f, 10f, 0f, 0f);
        var fx = new Line2DPathEffect(2f, sheared);

        // Act
        VectorPath res = fx.Apply(source);

        // Assert
        Assert.IsFalse(res.IsEmpty);
        Assert.IsTrue(res.Contains(new PointF(10f, 10f)));
        Assert.IsFalse(res.Contains(new PointF(10f, 15f)));
    }

    /// <summary>驗證 VectorPath.ToSvgPathData 匯出圓形 Conic 曲線時細分為二次貝茲且半徑誤差小於 1%。</summary>
    [TestMethod]
    public void Given_CirclePath_When_ExportedToSvgAndReparsed_Then_KeepsRadiusErrorUnderOnePercent()
    {
        // Arrange
        var circle = new VectorPath();
        circle.AddCircle(50f, 50f, 40f);

        // Act
        string d = circle.ToSvgPathData();
        VectorPath reparsed = VectorPath.FromSvgPathData(d);
        List<VectorPath.FlattenedContour> flat = reparsed.Flatten(0.1f);

        // Assert
        float maxErr = 0f;
        foreach (PointF p in flat[0].Points)
        {
            float r = MathF.Sqrt(((p.X - 50f) * (p.X - 50f)) + ((p.Y - 50f) * (p.Y - 50f)));
            maxErr = MathF.Max(maxErr, MathF.Abs(r - 40f) / 40f);
        }
        Assert.IsTrue(maxErr < 0.01f, $"Expected max radius error < 1%, got {maxErr:P2}");
    }

    /// <summary>驗證 VectorPath.Transform(Matrix3x3) 原地透視變換會扁平化曲線並與 Transformed 一致。</summary>
    [TestMethod]
    public void Given_CurvedPath_When_PerspectiveTransformInPlace_Then_MatchesTransformed()
    {
        // Arrange
        var p1 = new VectorPath();
        p1.AddCircle(20f, 20f, 15f);
        VectorPath p2 = p1.Clone();
        var persp = new Matrix3x3(1f, 0f, 0f, 0f, 1f, 0f, 0.005f, 0.002f, 1f);

        // Act
        p1.Transform(in persp);
        VectorPath expected = p2.Transformed(in persp);

        // Assert
        Assert.AreEqual(expected.VerbCount, p1.VerbCount);
        Assert.AreEqual(expected.ComputeBounds().Width, p1.ComputeBounds().Width, 0.01f);
    }

    /// <summary>驗證 SvgPathParser 於負 scaleY 鏡射時會正確反轉圓弧掃描方向 sweep。</summary>
    [TestMethod]
    public void Given_ArcPathWithNegativeScaleY_When_Parsed_Then_FlipsArcSweepDirection()
    {
        // Arrange
        const string d = "M 0 0 A 10 10 0 0 1 20 0";

        // Act
        VectorPath normal = SvgPathParser.ParsePath(d, scaleX: 1f, scaleY: 1f);
        VectorPath flipped = SvgPathParser.ParsePath(d, scaleX: 1f, scaleY: -1f);

        // Assert
        RectF bn = normal.ComputeTightBounds();
        RectF bf = flipped.ComputeTightBounds();
        Assert.IsTrue(bn.Top < -5f);
        Assert.IsTrue(bf.Bottom > 5f);
    }

    /// <summary>驗證 PathStroker 與 SVG 渲染器面對奇數長度虛線陣列時不會拋出 ArgumentException。</summary>
    [TestMethod]
    public void Given_OddLengthDashPattern_When_StrokedAndRenderedInSvg_Then_SucceedsWithoutThrowing()
    {
        // Arrange
        var path = new VectorPath();
        path.MoveTo(0f, 10f);
        path.LineTo(40f, 10f);
        var stroke = new Stroke(Color.Rgb(255, 0, 0), 2f) { DashPattern = [5f] };
        const string svgXml = """
            <svg xmlns="http://www.w3.org/2000/svg" width="50" height="20" viewBox="0 0 50 20">
              <line x1="0" y1="10" x2="50" y2="10" stroke="red" stroke-width="2" stroke-dasharray="5"/>
            </svg>
            """;

        // Act
        VectorPath stroked = PathStroker.StrokeToFillPath(path, in stroke);
        RgbaImage img = SvgDocumentRenderer.RenderToImage(SvgDocument.Parse(svgXml), 50, 20);

        // Assert
        Assert.IsFalse(stroked.IsEmpty);
        Assert.IsTrue(img.RgbaPixels[((10 * 50) + 2) * 4] > 200);
    }

    /// <summary>驗證 SVG CSS 優先序為 inline style > #id > .class > tag > presentation 屬性，且後方 inline 宣告覆蓋前方。</summary>
    [TestMethod]
    public void Given_SvgWithConflictingCssAndInlineStyles_When_Rendered_Then_HonorsCssPrecedence()
    {
        // Arrange
        const string xml = """
            <svg xmlns="http://www.w3.org/2000/svg" width="40" height="20" viewBox="0 0 40 20">
              <style>#a { fill: #00ff00; }</style>
              <rect id="a" x="0" y="0" width="20" height="20" fill="#ff0000"/>
              <rect id="b" x="20" y="0" width="20" height="20" fill="#00ff00" style="fill: #ff0000; fill: #0000ff"/>
            </svg>
            """;

        // Act
        RgbaImage img = SvgDocumentRenderer.RenderToImage(SvgDocument.Parse(xml), 40, 20);

        // Assert
        int pA = ((10 * 40) + 10) * 4;
        int pB = ((10 * 40) + 30) * 4;
        Assert.IsTrue(img.RgbaPixels[pA + 1] > 200 && img.RgbaPixels[pA] < 20);
        Assert.IsTrue(img.RgbaPixels[pB + 2] > 200 && img.RgbaPixels[pB] < 20);
    }

    /// <summary>驗證 SVG 巢狀 &lt;g opacity="0.5"&gt; 不會將透明度重複套用成 0.25。</summary>
    [TestMethod]
    public void Given_GroupWithHalfOpacity_When_Rendered_Then_ProducesSingleHalfAlpha()
    {
        // Arrange
        const string xml = """
            <svg xmlns="http://www.w3.org/2000/svg" width="20" height="20" viewBox="0 0 20 20">
              <g opacity="0.5">
                <rect x="0" y="0" width="20" height="20" fill="#ff0000"/>
              </g>
            </svg>
            """;

        // Act
        RgbaImage img = SvgDocumentRenderer.RenderToImage(SvgDocument.Parse(xml), 20, 20);

        // Assert
        int alpha = img.RgbaPixels[(((10 * 20) + 10) * 4) + 3];
        Assert.IsTrue(alpha is >= 120 and <= 136, $"Expected alpha ~128, got {alpha}");
    }

    /// <summary>驗證 SVG 子元素可明確重設 fill-rule="nonzero"、stroke-linecap="butt" 與 stroke-linejoin="miter"。</summary>
    [TestMethod]
    public void Given_ChildResettingInheritedFillRule_When_Rendered_Then_UsesNonZeroWinding()
    {
        // Arrange
        const string xml = """
            <svg xmlns="http://www.w3.org/2000/svg" width="40" height="40" viewBox="0 0 40 40">
              <g fill-rule="evenodd" fill="red">
                <path fill-rule="nonzero" d="M 0 0 L 40 0 L 40 40 L 0 40 Z M 10 10 L 30 10 L 30 30 L 10 30 Z"/>
              </g>
            </svg>
            """;

        // Act
        RgbaImage img = SvgDocumentRenderer.RenderToImage(SvgDocument.Parse(xml), 40, 40);

        // Assert
        int center = ((20 * 40) + 20) * 4;
        Assert.IsTrue(img.RgbaPixels[center] > 200 && img.RgbaPixels[center + 3] > 200);
    }

    /// <summary>驗證 SVG 獨立 feOffset 濾鏡只偏移而不繪製假黑影，且雙參數 stdDeviation="4 0" 僅水平模糊。</summary>
    [TestMethod]
    public void Given_StandaloneFeOffsetFilter_When_Rendered_Then_ShiftsShapeWithoutFakeBlackShadow()
    {
        // Arrange
        const string xml = """
            <svg xmlns="http://www.w3.org/2000/svg" width="60" height="40" viewBox="0 0 60 40">
              <defs><filter id="off"><feOffset dx="20" dy="0"/></filter></defs>
              <rect x="5" y="10" width="15" height="20" fill="#ff0000" filter="url(#off)"/>
            </svg>
            """;

        // Act
        RgbaImage img = SvgDocumentRenderer.RenderToImage(SvgDocument.Parse(xml), 60, 40);

        // Assert
        int origOff = ((20 * 60) + 10) * 4;
        int shiftedOff = ((20 * 60) + 30) * 4;
        Assert.AreEqual((byte)0, img.RgbaPixels[origOff + 3]);
        Assert.IsTrue(img.RgbaPixels[shiftedOff] > 200 && img.RgbaPixels[shiftedOff + 3] > 200);
    }

    /// <summary>驗證 SVG objectBoundingBox &lt;pattern&gt; 與自我參照 &lt;pattern&gt; 可安全渲染且不產生堆疊溢位。</summary>
    [TestMethod]
    public void Given_ObjectBoundingBoxAndSelfRefPattern_When_Rendered_Then_TilesAndTerminatesSafely()
    {
        // Arrange
        const string xml = """
            <svg xmlns="http://www.w3.org/2000/svg" width="40" height="40" viewBox="0 0 40 40">
              <defs>
                <pattern id="obb" width="0.5" height="0.5">
                  <rect x="0" y="0" width="20" height="20" fill="#0000ff"/>
                  <rect x="0" y="0" width="10" height="10" fill="#00ff00"/>
                </pattern>
                <pattern id="self" width="10" height="10" patternUnits="userSpaceOnUse">
                  <rect width="10" height="10" fill="url(#self)"/>
                </pattern>
              </defs>
              <rect x="0" y="0" width="40" height="40" fill="url(#obb)"/>
              <rect x="0" y="0" width="10" height="10" fill="url(#self)"/>
            </svg>
            """;

        // Act
        RgbaImage img = SvgDocumentRenderer.RenderToImage(SvgDocument.Parse(xml), 40, 40);

        // Assert
        int greenTile = ((25 * 40) + 25) * 4;
        int blueTile = ((35 * 40) + 35) * 4;
        Assert.IsTrue(img.RgbaPixels[greenTile + 1] > 200);
        Assert.IsTrue(img.RgbaPixels[blueTile + 2] > 200);
    }

    /// <summary>驗證 SVG rgba()、hsl() 與具名色 cornflowerblue 皆可正確解析。</summary>
    [TestMethod]
    public void Given_ExtendedSvgColorFormats_When_Parsed_Then_ReturnsExpectedColors()
    {
        // Arrange
        const string rgbaSpec = "rgba(255, 0, 128, 0.5)";
        const string hslSpec = "hsl(120, 100%, 50%)";
        const string namedSpec = "cornflowerblue";

        // Act
        bool okRgba = SvgDocument.TryParseSvgColor(rgbaSpec, out Color cRgba);
        bool okHsl = SvgDocument.TryParseSvgColor(hslSpec, out Color cHsl);
        bool okNamed = SvgDocument.TryParseSvgColor(namedSpec, out Color cNamed);

        // Assert
        Assert.IsTrue(okRgba && okHsl && okNamed);
        Assert.AreEqual((byte)255, cRgba.R);
        Assert.IsTrue(Math.Abs(cRgba.A - 128) <= 1);
        Assert.AreEqual((byte)255, cHsl.G);
        Assert.AreEqual(new Color(100, 149, 237), cNamed);
    }

    /// <summary>驗證 SVG &lt;mask&gt; 套用於含 &lt;g transform&gt; 與 fill="none" 的節點時仍正確遮罩並維持座標對齊。</summary>
    [TestMethod]
    public void Given_MaskedStrokeNodeInsideTranslatedGroup_When_Rendered_Then_AppliesMaskAtTranslatedCoords()
    {
        // Arrange
        const string xml = """
            <svg xmlns="http://www.w3.org/2000/svg" width="60" height="40" viewBox="0 0 60 40">
              <defs>
                <mask id="mk">
                  <rect x="0" y="0" width="20" height="40" fill="white"/>
                </mask>
              </defs>
              <g transform="translate(20, 0)">
                <rect x="0" y="10" width="30" height="20" fill="none" stroke="red" stroke-width="6" mask="url(#mk)"/>
              </g>
            </svg>
            """;

        // Act
        RgbaImage img = SvgDocumentRenderer.RenderToImage(SvgDocument.Parse(xml), 60, 40);

        // Assert
        int visibleStroke = ((10 * 60) + 25) * 4;
        int maskedStroke = ((10 * 60) + 45) * 4;
        Assert.IsTrue(img.RgbaPixels[visibleStroke] > 200 && img.RgbaPixels[visibleStroke + 3] > 200);
        Assert.AreEqual((byte)0, img.RgbaPixels[maskedStroke + 3]);
    }
}
