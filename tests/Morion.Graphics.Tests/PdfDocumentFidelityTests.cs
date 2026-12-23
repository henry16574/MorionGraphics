using System.IO.Compression;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Documents;
using Morion.Graphics.Drawing;
using Morion.Graphics.Typography;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證 <see cref="PdfDocumentWriter"/> 單一操作色彩 Alpha (/ExtGState) 與精確有理圓錐曲線升階 (ConicTo → Cubic)。
/// </summary>
[TestClass]
public sealed class PdfDocumentFidelityTests
{
    /// <summary>
    /// 驗證半透明填色矩形會於 PDF 資源字典輸出 /ExtGState、/ca、/CA 並於內容串流輸出 gs 指令。
    /// </summary>
    [TestMethod]
    public void Given_TranslucentFillRect_When_WritePdf_Then_EmitsExtGStateAndGsOperator()
    {
        // Arrange
        using var ms = new MemoryStream();
        using var writer = new PdfDocumentWriter(ms, autoDiscoverSystemFont: false);

        // Act
        using (FrameCanvas canvas = writer.BeginPage(200f, 120f))
        {
            canvas.FillRect(new RectF(10f, 10f, 80f, 40f), new Color(255, 64, 32, 128));
        }
        writer.Close();

        // Assert
        string pdfText = Encoding.Latin1.GetString(ms.ToArray());
        StringAssert.Contains(pdfText, "/ExtGState");
        StringAssert.Contains(pdfText, "/ca 0.502");
        StringAssert.Contains(pdfText, "/CA 0.502");
        string content = DecompressFirstFlateStream(ms.ToArray());
        StringAssert.Contains(content, "gs");
    }

    /// <summary>
    /// 驗證半透明文字繪製會套用 per-op /ExtGState 透明度而非忽略 Color.A。
    /// </summary>
    [TestMethod]
    public void Given_TranslucentDrawText_When_WritePdf_Then_EmitsExtGStateInPageAndContent()
    {
        // Arrange
        using var ms = new MemoryStream();
        using var writer = new PdfDocumentWriter(ms, autoDiscoverSystemFont: false);
        var style = new TextStyle("Helvetica", 16f, new Color(0, 128, 255, 64));

        // Act
        using (FrameCanvas canvas = writer.BeginPage(300f, 100f))
        {
            canvas.DrawText("Alpha", new PointF(20f, 20f), in style);
        }
        writer.Close();

        // Assert
        string pdfText = Encoding.Latin1.GetString(ms.ToArray());
        StringAssert.Contains(pdfText, "/ExtGState");
        StringAssert.Contains(pdfText, "/ca 0.251");
        string content = DecompressFirstFlateStream(ms.ToArray());
        StringAssert.Contains(content, "gs");
    }

    /// <summary>
    /// 驗證完全不透明繪圖不會輸出多餘的 /ExtGState 字典項目。
    /// </summary>
    [TestMethod]
    public void Given_OpaqueFillRectOnly_When_WritePdf_Then_OmitsExtGStateDictionary()
    {
        // Arrange
        using var ms = new MemoryStream();
        using var writer = new PdfDocumentWriter(ms, autoDiscoverSystemFont: false);

        // Act
        using (FrameCanvas canvas = writer.BeginPage(200f, 120f))
        {
            canvas.FillRect(new RectF(10f, 10f, 80f, 40f), new Color(20, 40, 200, 255));
        }
        writer.Close();

        // Assert
        string pdfText = Encoding.Latin1.GetString(ms.ToArray());
        Assert.IsFalse(pdfText.Contains("/ExtGState", StringComparison.Ordinal), "Opaque page should not emit /ExtGState.");
    }

    /// <summary>
    /// 驗證 VectorPath.ConicTo 會以精確有理貝茲係數 k = 4w / (3*(1+w)) 升階為三次貝茲曲線控制點。
    /// </summary>
    [TestMethod]
    public void Given_VectorPathWithConicTo_When_WritePdf_Then_EmitsExactRationalCubicControlPoints()
    {
        // Arrange
        using var ms = new MemoryStream();
        using var writer = new PdfDocumentWriter(ms, autoDiscoverSystemFont: false);
        float w = MathF.Sqrt(0.5f);
        var path = new VectorPath();
        path.MoveTo(0f, 100f);
        path.ConicTo(100f, 100f, 100f, 0f, w);
        var paint = new Paint { Color = Color.Black, IsStroke = true, StrokeWidth = 2f };

        // Act
        using (FrameCanvas canvas = writer.BeginPage(200f, 200f))
        {
            canvas.DrawPath(path, paint);
        }
        writer.Close();

        // Assert
        // For p0=(0,100), cc=(100,100), p1=(100,0), ph=200, k=4w/(3*(1+w)) ≈ 0.552285:
        // c1=(55.23, 100) -> PDF (55.23, 100); c2=(100, 55.23) -> PDF (100, 144.77); end=(100,0) -> PDF (100, 200)
        string content = DecompressFirstFlateStream(ms.ToArray());
        StringAssert.Contains(content, "55.23 100 100 144.77 100 200 c");
    }

    /// <summary>
    /// 驗證空白頁面 PDF 仍能正常輸出合法 %PDF-1.7 標頭與 %%EOF 結尾（反面邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_EmptyPage_When_WritePdf_Then_ProducesValidHeaderAndTrailer()
    {
        // Arrange
        using var ms = new MemoryStream();
        using var writer = new PdfDocumentWriter(ms, autoDiscoverSystemFont: false);

        // Act
        using (FrameCanvas _ = writer.BeginPage(100f, 100f))
        {
        }
        writer.Close();

        // Assert
        string pdfText = Encoding.Latin1.GetString(ms.ToArray());
        StringAssert.StartsWith(pdfText, "%PDF-1.7");
        StringAssert.Contains(pdfText, "%%EOF");
        Assert.AreEqual(1, writer.PageCount);
    }

    private static string DecompressFirstFlateStream(byte[] pdfBytes)
    {
        byte[] marker = "stream\n"u8.ToArray();
        byte[] endMarker = "\nendstream"u8.ToArray();
        int start = pdfBytes.AsSpan().IndexOf(marker);
        Assert.IsTrue(start >= 0, "No stream marker found in PDF.");
        int dataStart = start + marker.Length;
        int end = pdfBytes.AsSpan(dataStart).IndexOf(endMarker);
        Assert.IsTrue(end > 0, "No endstream marker found in PDF.");
        using var input = new MemoryStream(pdfBytes, dataStart, end);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var reader = new StreamReader(zlib, Encoding.Latin1);
        return reader.ReadToEnd();
    }
}
