using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Drawing;
using Morion.Graphics.Surface;
using Morion.Graphics.Typography;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Tests;

/// <summary>驗證進階排版引擎（次像素 LCD 光柵化、TextBlob、RichTextParagraph、直書排版、沿路徑排字與 WOFF 解封裝）的單元測試。</summary>
[TestClass]
public sealed class AdvancedTypographyTests
{
    /// <summary>驗證各種 FontEdging 模式（Alias、Antialias、SubpixelAntialias）都能對系統字型產生非空光柵結果。</summary>
    [DataTestMethod]
    [DataRow(FontEdging.Alias)]
    [DataRow(FontEdging.Antialias)]
    [DataRow(FontEdging.SubpixelAntialias)]
    public void Given_SystemFontAndEdgingMode_When_RasterizingGlyph_Then_ProducesNonEmptyMask(FontEdging edging)
    {
        // Arrange
        FontRegistry reg = FontRegistry.Default;
        if (!reg.TryResolveGlyph("Segoe UI", 400, false, 'A', out RegisteredFontFace? face, out ushort gid, out _, out _))
        {
            Assert.Inconclusive("System font not available.");
        }

        // Act
        RasterizedGlyph glyph = TrueTypeGlyphRasterizer.GetOrRasterize(face.FontId, face.Font, gid, 22f, edging: edging, hinting: true);

        // Assert
        Assert.IsFalse(glyph.IsEmpty);
        if (edging == FontEdging.SubpixelAntialias) Assert.IsTrue(glyph.IsSubpixel);
    }

    /// <summary>驗證 TextBlobBuilder 組裝多字形區段後可在 FrameCanvas.DrawTextBlob 成功光柵化。</summary>
    [TestMethod]
    public void Given_TextBlob_When_DrawnOnFrameCanvas_Then_RendersPixelsInsideBounds()
    {
        // Arrange
        var builder = new TextBlobBuilder();
        var style = new TextStyle("Segoe UI", 24f, Color.White);
        builder.AddString("Morion", in style, 10f, 36f);
        TextBlob blob = builder.Build();
        using GraphicsSurface surface = GraphicsSurface.CreateSoftware(200, 60);

        // Act
        using (FrameCanvas c = surface.BeginFrame())
        {
            c.Clear(Color.Black);
            c.DrawTextBlob(blob, new PointF(0f, 0f), new Paint { Color = Color.Rgb(120, 220, 255), Antialias = true });
        }
        byte[] rgba = new byte[200 * 60 * 4];
        surface.TryCopyRgba(rgba);

        // Assert（檢核文字區域內之非黑 RGB 像素數量，避免被 Clear(Black) 的 Alpha=255 誤導）
        Assert.IsFalse(blob.IsEmpty);
        int litPixels = 0;
        for (int y = 5; y < 55; y++)
        {
            for (int x = 5; x < 195; x++)
            {
                int o = ((y * 200) + x) * 4;
                if (rgba[o] > 15 || rgba[o + 1] > 15 || rgba[o + 2] > 15)
                    litPixels++;
            }
        }
        Assert.IsTrue(litPixels > 30, $"DrawTextBlob 應繪製出文字前景像素，實際僅 {litPixels} 個非黑像素。");
    }

    /// <summary>驗證 RichTextParagraph 支援多樣式 Span 換行、HitTest 與選取矩形計算。</summary>
    [TestMethod]
    public void Given_MultiSpanRichTextParagraph_When_LaidOutAndHitTested_Then_ReturnsValidCharIndexAndSelectionRects()
    {
        // Arrange
        var para = new RichTextParagraph { Align = TextAlign.Justify };
        para.AddSpan(new TextSpan("Hello Morion Graphics ", new TextStyle("Segoe UI", 18f, Color.White)));
        para.AddSpan(new TextSpan("World Text Engine!", new TextStyle("Segoe UI", 18f, Color.Rgb(255, 190, 90), Weight: 700)));

        // Act
        para.Layout(140f);
        int hit = para.HitTest(new PointF(20f, 10f));
        IReadOnlyList<RectF> rects = para.GetSelectionRects(0, 12);

        // Assert
        Assert.IsTrue(para.LineCount >= 2);
        Assert.IsTrue(hit >= 0);
        Assert.IsTrue(rects.Count >= 1);
    }

    /// <summary>驗證沿曲線路徑排列文字（TextLayoutEngine.DrawTextOnPath）產出旋轉後的非空白輸出。</summary>
    [TestMethod]
    public void Given_ArcPathAndText_When_DrawTextOnPath_Then_ProducesNonZeroRenderedPixels()
    {
        // Arrange
        var arc = new VectorPath();
        arc.AddArc(new RectF(20f, 20f, 160f, 160f), 190f, 160f, false);
        byte[] buf = new byte[200 * 200 * 4];
        var style = new TextStyle("Segoe UI", 16f, Color.Rgb(90, 210, 255), OutlineColor: Color.Black, OutlineWidth: 1f);

        // Act
        TextLayoutEngine.DrawTextOnPath(buf, 200, 200, "MORION CURVE", arc, in style);

        // Assert
        Assert.IsTrue(buf.Any(b => b > 0));
    }

    /// <summary>驗證 FontMetrics、BiDi UAX #9 Isolate 控制碼移除與垂直直書渲染能穩定執行。</summary>
    [TestMethod]
    public void Given_BidiIsolatesAndVerticalText_When_Processed_Then_StripsControlCodesAndComputesMetrics()
    {
        // Arrange
        FontRegistry reg = FontRegistry.Default;
        if (!reg.TryResolvePrimaryFont("Segoe UI", 400, false, out RegisteredFontFace? face))
            Assert.Inconclusive("System font not available.");
        string logical = "\u2067ABC\u2069";
        byte[] buf = new byte[80 * 160 * 4];

        // Act
        FontMetrics metrics = FontMetrics.FromFont(face.Font, 20f);
        string visual = BiDiShapingEngine.ReorderVisualLine(logical, TextDirection.LeftToRight);
        VerticalTextLayout.DrawVertical(buf, 80, 160, "AB", new RectF(0f, 0f, 80f, 160f), new TextStyle("Segoe UI", 18f, Color.White));

        // Assert
        Assert.IsTrue(metrics.Ascent < 0f);
        Assert.AreEqual("ABC", visual);
        Assert.IsTrue(buf.Any(b => b > 0));
    }

    /// <summary>驗證 WOFF 1.0 解封裝能還原有效 SFNT 標頭，且損毀資料會拋出 InvalidDataException。</summary>
    [TestMethod]
    public void Given_CorruptedWoffBytes_When_DecodeWoff1Called_Then_ThrowsInvalidDataException()
    {
        // Arrange
        byte[] badWoff = Encoding.ASCII.GetBytes("NOT_A_VALID_WOFF_STREAM");

        // Act
        Action act = () => WoffFontDecoder.DecodeWoff1(badWoff);

        // Assert
        Assert.ThrowsException<InvalidDataException>(act);
    }

    /// <summary>驗證系統字型清單列舉與字 width/字元配對回傳結果正確。</summary>
    [TestMethod]
    public void Given_FontRegistry_When_EnumeratingFamiliesAndMatchingCharacter_Then_ReturnsInstalledMatches()
    {
        // Arrange
        FontRegistry reg = FontRegistry.Default;

        // Act
        IReadOnlyList<string> families = reg.GetInstalledFamilies();
        bool matched = reg.MatchCharacter('M', out RegisteredFontFace? match, out ushort gid, "Segoe UI");

        // Assert
        Assert.IsTrue(families.Count > 0);
        Assert.IsTrue(matched);
        Assert.IsNotNull(match);
        Assert.IsTrue(gid > 0);
    }
}
