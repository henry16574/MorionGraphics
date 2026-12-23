using System.IO.Compression;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Documents;
using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;
using Morion.Graphics.Lottie;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Tests;

/// <summary>驗證 PDF / SVG / XPS 文件寫入器、RecordedPicture BVH 與序列化、完整 SVG DOM 以及 Lottie 動畫的單元測試。</summary>
[TestClass]
public sealed class DocumentsSvgAndLottieTests
{
    /// <summary>驗證 PdfDocumentWriter 生成具備 FlateDecode 串流、XRef 與 %%EOF 結尾的有效多頁 PDF 文件。</summary>
    [TestMethod]
    public void Given_PdfDocumentWriter_When_WritingMultiPageVectorContent_Then_ProducesValidPdf17Stream()
    {
        // Arrange
        using var ms = new MemoryStream();

        // Act
        int pageCount;
        using (var pdf = new PdfDocumentWriter(ms, new DocumentMetadata("Test PDF", "Morion")))
        {
            using (FrameCanvas p1 = pdf.BeginPage(400f, 300f))
            {
                p1.Clear(Color.White);
                p1.FillRoundRect(new RectF(20f, 20f, 120f, 80f), 10f, Color.Rgb(30, 120, 220));
                p1.DrawText("Page 1", new RectF(30f, 120f, 200f, 30f), new TextStyle("Segoe UI", 16f, Color.Black));
            }
            using (FrameCanvas p2 = pdf.BeginPage(400f, 300f))
            {
                p2.FillEllipse(new RectF(50f, 50f, 80f, 80f), Color.Rgb(240, 90, 40));
            }
            pageCount = pdf.PageCount;
        }
        string ascii = Encoding.ASCII.GetString(ms.ToArray());

        // Assert
        Assert.AreEqual(2, pageCount);
        StringAssert.Contains(ascii, "%PDF-1.7");
        StringAssert.Contains(ascii, "/FlateDecode");
        StringAssert.Contains(ascii, "%%EOF");
    }

    /// <summary>驗證 SvgDocumentWriter 輸出的 XML 含 SVG 標記、漸層與向量圖形元素。</summary>
    [TestMethod]
    public void Given_SvgDocumentWriter_When_WritingShapesAndGradients_Then_EmitsValidSvgXml()
    {
        // Arrange
        using var ms = new MemoryStream();

        // Act
        using (var svg = new SvgDocumentWriter(ms, new DocumentMetadata("SVG Out")))
        {
            using FrameCanvas c = svg.BeginPage(300f, 200f);
            c.FillLinearGradient(new RectF(0f, 0f, 300f, 200f), 8f, 45f, [new(0f, Color.Rgb(20, 40, 80)), new(1f, Color.Rgb(80, 160, 255))]);
            c.DrawText("Morion SVG", new RectF(20f, 30f, 200f, 30f), new TextStyle("Segoe UI", 18f, Color.White));
        }
        string xml = Encoding.UTF8.GetString(ms.ToArray());

        // Assert
        StringAssert.Contains(xml, "<svg xmlns=\"http://www.w3.org/2000/svg\"");
        StringAssert.Contains(xml, "<linearGradient");
        StringAssert.Contains(xml, "Morion SVG");
    }

    /// <summary>驗證 XpsDocumentWriter 生成有效 OPC ZIP 封裝結構（[Content_Types].xml 與 FixedPage）。</summary>
    [TestMethod]
    public void Given_XpsDocumentWriter_When_ClosingDocument_Then_WritesValidOpenXpsZipArchive()
    {
        // Arrange
        using var ms = new MemoryStream();

        // Act
        using (var xps = new XpsDocumentWriter(ms))
        {
            using FrameCanvas c = xps.BeginPage(200f, 200f);
            c.FillRect(new RectF(10f, 10f, 80f, 80f), Color.Rgb(255, 100, 50));
            c.DrawText("XPS", new RectF(15f, 110f, 100f, 24f), new TextStyle("Segoe UI", 14f, Color.Black));
        }
        ms.Position = 0;
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);

        // Assert
        Assert.IsNotNull(zip.GetEntry("[Content_Types].xml"));
        Assert.IsNotNull(zip.GetEntry("FixedDocumentSequence.fdseq"));
        Assert.IsNotNull(zip.GetEntry("Documents/1/Pages/1.fpage"));
    }

    /// <summary>驗證 RecordedPicture BVH 空間剔除僅重播可視區域內的圖形，且二進位序列化／反序列化保持一致。</summary>
    [TestMethod]
    public void Given_RecordedPictureWithSpreadPrimitives_When_PlaybackWithCullRectAndRoundTrip_Then_CullsOutsideOps()
    {
        // Arrange
        using var recorder = new PictureRecorder();
        using (FrameCanvas rc = recorder.BeginRecording(500f, 500f))
        {
            rc.FillRect(new RectF(10f, 10f, 40f, 40f), Color.Rgb(255, 0, 0));
            rc.FillRect(new RectF(350f, 350f, 50f, 50f), Color.Rgb(0, 255, 0));
        }
        RecordedPicture pic = recorder.EndRecording();
        using var ms = new MemoryStream();
        using GraphicsSurface surface = GraphicsSurface.CreateSoftware(200, 200);

        // Act
        pic.Serialize(ms);
        ms.Position = 0;
        RecordedPicture restored = RecordedPicture.Deserialize(ms);
        int replayed = 0;
        using (FrameCanvas c = surface.BeginFrame())
        {
            replayed = c.DrawPicture(restored, cullRect: new RectF(0f, 0f, 100f, 100f));
        }

        // Assert
        Assert.AreEqual(2, pic.OpCount);
        Assert.AreEqual(1, replayed);
    }

    /// <summary>驗證完整 SVG DOM 解析與渲染支援 defs/use/gradient/path，且阻擋 XXE DTD。</summary>
    [TestMethod]
    public void Given_FullSvgDomWithDefsAndUse_When_RenderedToImage_Then_ProducesNonEmptyPixels()
    {
        // Arrange
        const string svgXml = """
            <svg xmlns="http://www.w3.org/2000/svg" width="120" height="120" viewBox="0 0 120 120">
              <defs>
                <linearGradient id="g1" x1="0%" y1="0%" x2="100%" y2="100%">
                  <stop offset="0%" stop-color="#ff5500"/>
                  <stop offset="100%" stop-color="#0099ff"/>
                </linearGradient>
                <circle id="badge" cx="20" cy="20" r="15"/>
              </defs>
              <rect x="10" y="10" width="100" height="100" rx="14" fill="url(#g1)"/>
              <use href="#badge" x="40" y="40" fill="#ffffff"/>
            </svg>
            """;

        // Act
        SvgDocument doc = SvgDocument.Parse(svgXml);
        RgbaImage img = SvgDocumentRenderer.RenderToImage(doc);

        // Assert
        Assert.AreEqual(120, img.Width);
        Assert.IsTrue(img.RgbaPixels[((60 * 120) + 60) * 4 + 3] > 200);
    }

    /// <summary>驗證 SVG 解析器遇到外部實體 DTD 時嚴格拋出 XmlException 以防禦 XXE。</summary>
    [TestMethod]
    public void Given_SvgWithDtdEntity_When_Parsed_Then_ThrowsXmlException()
    {
        // Arrange
        const string malicious = "<!DOCTYPE svg [<!ENTITY xxe SYSTEM \"file:///etc/passwd\">]><svg xmlns=\"http://www.w3.org/2000/svg\"/>";

        // Act
        Action act = () => SvgDocument.Parse(malicious);

        // Assert
        Assert.ThrowsException<System.Xml.XmlException>(act);
    }

    /// <summary>驗證 Bodymovin Lottie JSON 解析關鍵幀內插並在不同幀數繪製正確位置的移動向量圖形。</summary>
    [TestMethod]
    public void Given_AnimatedLottieJson_When_RenderingFrames0And30_Then_PositionInterpolatesAcrossFrames()
    {
        // Arrange
        const string lottieJson = """
            {
              "v":"5.7.0","fr":30,"ip":0,"op":60,"w":120,"h":120,"nm":"MoveBox",
              "layers":[
                {
                  "ind":1,"ty":4,"nm":"RectLayer","ip":0,"op":60,
                  "ks":{
                    "o":{"a":0,"k":100},
                    "r":{"a":0,"k":0},
                    "p":{"a":1,"k":[{"t":0,"s":[25,60],"e":[95,60],"o":{"x":0.4,"y":0},"i":{"x":0.6,"y":1}},{"t":30,"s":[95,60]}]},
                    "a":{"a":0,"k":[0,0]},
                    "s":{"a":0,"k":[100,100]}
                  },
                  "shapes":[
                    {"ty":"rc","nm":"R","p":{"a":0,"k":[0,0]},"s":{"a":0,"k":[30,30]},"r":{"a":0,"k":4}},
                    {"ty":"fl","nm":"F","c":{"a":0,"k":[0.2,0.8,1.0,1.0]},"o":{"a":0,"k":100}}
                  ]
                }
              ]
            }
            """;

        // Act
        LottieAnimation anim = LottieAnimation.Parse(lottieJson);
        RgbaImage f0 = LottieRenderer.RenderFrameToImage(anim, 0f);
        RgbaImage f30 = LottieRenderer.RenderFrameToImage(anim, 30f);

        // Assert
        Assert.AreEqual(2f, anim.DurationSeconds, 1e-3f);
        Assert.IsTrue(f0.RgbaPixels[((60 * 120) + 25) * 4 + 3] > 200);
        Assert.AreEqual(0, f0.RgbaPixels[((60 * 120) + 95) * 4 + 3]);
        Assert.IsTrue(f30.RgbaPixels[((60 * 120) + 95) * 4 + 3] > 200);
    }
}
