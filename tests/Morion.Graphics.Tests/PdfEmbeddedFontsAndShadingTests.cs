using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Documents;
using Morion.Graphics.Drawing;
using Morion.Graphics.Surface;
using Morion.Graphics.Typography;

namespace Morion.Graphics.Tests;

[TestClass]
public class PdfEmbeddedFontsAndShadingTests
{
    /// <summary>驗證 TrueTypeFontSubsetter 對真實字型執行子集化時可大幅縮減位元組並可由 TrueTypeFontParser 重新解析。</summary>
    [TestMethod]
    public void Given_RealWindowsTrueTypeFont_When_SubsetCreatedForSubsetCodePoints_Then_ReducesSizeAndRemainsValidSfnt()
    {
        // Arrange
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
        string? fontPath = candidates.FirstOrDefault(File.Exists);
        if (fontPath is null) Assert.Inconclusive("No system TrueType font available for subsetting check.");
        byte[] raw = File.ReadAllBytes(fontPath);
        ParsedFont parsed = TrueTypeFontParser.Parse(raw);
        int[] codePoints = ['M', 'o', 'r', 'i', 'n', ' '];

        // Act
        TrueTypeSubsetResult subset = TrueTypeFontSubsetter.CreateSubset(parsed, codePoints);
        ParsedFont reparsed = TrueTypeFontParser.Parse(subset.FontBytes);

        // Assert
        Assert.IsTrue(subset.FontBytes.Length < raw.Length / 2, $"Subset should be much smaller ({subset.FontBytes.Length} vs {raw.Length}).");
        Assert.IsTrue(reparsed.GetGlyphId('M') > 0);
        Assert.IsTrue(reparsed.GetAdvanceWidth1000(reparsed.GetGlyphId('M')) > 0);
    }

    /// <summary>驗證 TrueTypeFontSubsetter 傳入 null 字型時應拋出 ArgumentNullException。</summary>
    [TestMethod]
    public void Given_NullParsedFont_When_CreateSubset_Then_ThrowsArgumentNullException()
    {
        // Arrange
        ParsedFont? nullFont = null;

        // Act
        Action act = () => TrueTypeFontSubsetter.CreateSubset(nullFont!, ['A']);

        // Assert
        Assert.ThrowsException<ArgumentNullException>(act);
    }

    /// <summary>驗證 PdfDocumentWriter 繪製繁體中文 Unicode 文字時應內嵌 Type0 Identity-H 字型、ToUnicode 與字型串流。</summary>
    [TestMethod]
    public void Given_UnicodeCjkText_When_PdfDocumentExported_Then_EmbedsType0CidFontAndToUnicode()
    {
        // Arrange
        using var ms = new MemoryStream();
        using (var pdf = new PdfDocumentWriter(ms, new DocumentMetadata("CJK PDF", "Morion")))
        {
            using FrameCanvas canvas = pdf.BeginPage(400f, 200f);
            canvas.Clear(Color.White);
            canvas.DrawText("Morion 繁體中文測試", new RectF(20f, 40f, 360f, 40f),
                new TextStyle("Microsoft JhengHei", 18f, Color.Black));
        }

        // Act
        string pdfText = Encoding.ASCII.GetString(ms.ToArray());

        // Assert
        StringAssert.Contains(pdfText, "/Subtype /Type0");
        StringAssert.Contains(pdfText, "/Encoding /Identity-H");
        StringAssert.Contains(pdfText, "/ToUnicode");
    }

    /// <summary>驗證 PdfDocumentWriter 繪製線性漸層時應輸出原生 PDF /ShadingType 2 與 /Shading 資源。</summary>
    [TestMethod]
    public void Given_LinearGradientFill_When_PdfDocumentExported_Then_EmitsNativePdfType2Shading()
    {
        // Arrange
        using var ms = new MemoryStream();
        using (var pdf = new PdfDocumentWriter(ms))
        {
            using FrameCanvas canvas = pdf.BeginPage(300f, 200f);
            canvas.FillLinearGradient(new RectF(20f, 20f, 260f, 120f), 0f, 0f,
                [new(0f, Color.Rgb(255, 0, 0)), new(1f, Color.Rgb(0, 0, 255))]);
        }

        // Act
        string pdfText = Encoding.ASCII.GetString(ms.ToArray());

        // Assert
        StringAssert.Contains(pdfText, "/ShadingType 2");
        StringAssert.Contains(pdfText, "/Shading");
    }

    /// <summary>驗證 PdfDocumentWriter 繪製放射狀漸層時應輸出原生 PDF /ShadingType 3。</summary>
    [TestMethod]
    public void Given_RadialGradientFill_When_PdfDocumentExported_Then_EmitsNativePdfType3Shading()
    {
        // Arrange
        using var ms = new MemoryStream();
        using (var pdf = new PdfDocumentWriter(ms))
        {
            using FrameCanvas canvas = pdf.BeginPage(300f, 200f);
            canvas.FillRadialGradient(new RectF(20f, 20f, 200f, 200f), new PointF(0.5f, 0.5f), 0.5f, 0f,
                [new(0f, Color.Rgb(255, 255, 0)), new(1f, Color.Rgb(0, 255, 0))]);
        }

        // Act
        string pdfText = Encoding.ASCII.GetString(ms.ToArray());

        // Assert
        StringAssert.Contains(pdfText, "/ShadingType 3");
    }

    /// <summary>驗證 PdfDocumentWriter 使用透明圖層作用域時應輸出 /ExtGState 與透明度參數。</summary>
    [TestMethod]
    public void Given_OpacityScope_When_PdfDocumentExported_Then_EmitsExtGStateAlphaDictionary()
    {
        // Arrange
        using var ms = new MemoryStream();
        using (var pdf = new PdfDocumentWriter(ms))
        {
            using FrameCanvas canvas = pdf.BeginPage(200f, 200f);
            using (canvas.Opacity(0.5f))
            {
                canvas.FillRect(new RectF(10f, 10f, 100f, 100f), Color.Rgb(50, 120, 220));
            }
        }

        // Act
        string pdfText = Encoding.ASCII.GetString(ms.ToArray());

        // Assert
        StringAssert.Contains(pdfText, "/ExtGState");
        StringAssert.Contains(pdfText, "/ca 0.5");
    }

    /// <summary>驗證 PdfDocumentWriter 傳入 null 串流時應拋出 ArgumentNullException（反向邊界）。</summary>
    [TestMethod]
    public void Given_NullStream_When_ConstructPdfDocumentWriter_Then_ThrowsArgumentNullException()
    {
        // Arrange
        Stream? nullStream = null;

        // Act
        Action act = () => _ = new PdfDocumentWriter(nullStream!);

        // Assert
        Assert.ThrowsException<ArgumentNullException>(act);
    }
}
