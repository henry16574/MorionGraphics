using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Imaging;
using Morion.Graphics.Lottie;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Tests;

[TestClass]
public class SvgCssFiltersAndLottieAdvancedTests
{
    /// <summary>驗證 SvgDocument 支援 &lt;style&gt; CSS 選取器 (#id、.class、tag 優先權) 並正確套用填充色渲染。</summary>
    [TestMethod]
    public void Given_SvgWithCssStyleRules_When_RenderToImage_Then_AppliesSpecificityFillColors()
    {
        // Arrange
        string xml = """
            <svg xmlns="http://www.w3.org/2000/svg" width="80" height="80" viewBox="0 0 80 80">
              <style>
                rect { fill: #0000ff; }
                .box { fill: #00ff00; }
                #hero { fill: #ff0000; }
              </style>
              <rect id="hero" class="box" x="10" y="10" width="60" height="60"/>
            </svg>
            """;
        SvgDocument doc = SvgDocument.Parse(xml);

        // Act
        RgbaImage img = SvgDocumentRenderer.RenderToImage(doc, 80, 80);

        // Assert
        int center = ((40 * 80) + 40) * 4;
        Assert.IsTrue(img.RgbaPixels[center] > 200 && img.RgbaPixels[center + 1] < 20 && img.RgbaPixels[center + 2] < 20);
    }

    /// <summary>驗證 SvgDocument 支援 &lt;filter&gt; feDropShadow 濾鏡於形狀外側繪製柔和陰影像素。</summary>
    [TestMethod]
    public void Given_SvgWithFeDropShadowFilter_When_RenderToImage_Then_DrawsShadowBeyondShapeBounds()
    {
        // Arrange
        string xml = """
            <svg xmlns="http://www.w3.org/2000/svg" width="100" height="100" viewBox="0 0 100 100">
              <defs>
                <filter id="ds">
                  <feDropShadow dx="12" dy="12" stdDeviation="2" flood-color="#ff0000" flood-opacity="1"/>
                </filter>
              </defs>
              <rect x="20" y="20" width="40" height="40" fill="#ffffff" filter="url(#ds)"/>
            </svg>
            """;
        SvgDocument doc = SvgDocument.Parse(xml);

        // Act
        RgbaImage img = SvgDocumentRenderer.RenderToImage(doc, 100, 100);

        // Assert
        // (66, 66) is inside shifted shadow (32..72, 32..72) and outside white rect (20..60)
        int shOff = ((66 * 100) + 66) * 4;
        Assert.IsTrue(img.RgbaPixels[shOff + 3] > 50 && img.RgbaPixels[shOff] > 150);
    }

    /// <summary>驗證 SvgDocument 支援 &lt;pattern&gt; 平鋪填充於目標區域週期重複。</summary>
    [TestMethod]
    public void Given_SvgWithPatternFill_When_RenderToImage_Then_RepeatsPatternAcrossShape()
    {
        // Arrange
        string xml = """
            <svg xmlns="http://www.w3.org/2000/svg" width="80" height="80" viewBox="0 0 80 80">
              <defs>
                <pattern id="pat" width="20" height="20" patternUnits="userSpaceOnUse">
                  <rect x="0" y="0" width="20" height="20" fill="#0000ff"/>
                  <rect x="0" y="0" width="10" height="10" fill="#00ff00"/>
                </pattern>
              </defs>
              <rect x="0" y="0" width="80" height="80" fill="url(#pat)"/>
            </svg>
            """;
        SvgDocument doc = SvgDocument.Parse(xml);

        // Act
        RgbaImage img = SvgDocumentRenderer.RenderToImage(doc, 80, 80);

        // Assert
        int tileGreen = ((44 * 80) + 44) * 4; // (44, 44) wraps to (4, 4) -> green
        int tileBlue = ((54 * 80) + 54) * 4;  // (54, 54) wraps to (14, 14) -> blue
        Assert.IsTrue(img.RgbaPixels[tileGreen + 1] > 200);
        Assert.IsTrue(img.RgbaPixels[tileBlue + 2] > 200);
    }

    /// <summary>驗證 SvgDocument 支援 &lt;mask&gt; 遮罩僅顯示白色不透明遮罩區域內像素。</summary>
    [TestMethod]
    public void Given_SvgWithMask_When_RenderToImage_Then_MasksOutPixelsOutsideWhiteMask()
    {
        // Arrange
        string xml = """
            <svg xmlns="http://www.w3.org/2000/svg" width="80" height="80" viewBox="0 0 80 80">
              <defs>
                <mask id="m">
                  <rect x="0" y="0" width="80" height="80" fill="#000000"/>
                  <rect x="40" y="0" width="40" height="80" fill="#ffffff"/>
                </mask>
              </defs>
              <rect x="0" y="0" width="80" height="80" fill="#ff0000" mask="url(#m)"/>
            </svg>
            """;
        SvgDocument doc = SvgDocument.Parse(xml);

        // Act
        RgbaImage img = SvgDocumentRenderer.RenderToImage(doc, 80, 80);

        // Assert
        int leftOff = ((40 * 80) + 10) * 4;
        int rightOff = ((40 * 80) + 60) * 4;
        Assert.AreEqual(0, img.RgbaPixels[leftOff + 3]);
        Assert.IsTrue(img.RgbaPixels[rightOff] > 200 && img.RgbaPixels[rightOff + 3] > 200);
    }

    /// <summary>驗證 SvgDocument 參照不存在的 filter url 時應安全回退正常繪製形狀（反向）。</summary>
    [TestMethod]
    public void Given_SvgWithMissingFilterReference_When_RenderToImage_Then_FallsBackWithoutThrowing()
    {
        // Arrange
        string xml = """
            <svg xmlns="http://www.w3.org/2000/svg" width="60" height="60" viewBox="0 0 60 60">
              <rect x="10" y="10" width="40" height="40" fill="#1090ff" filter="url(#doesNotExist)"/>
            </svg>
            """;
        SvgDocument doc = SvgDocument.Parse(xml);

        // Act
        RgbaImage img = SvgDocumentRenderer.RenderToImage(doc, 60, 60);

        // Assert
        int center = ((30 * 60) + 30) * 4;
        Assert.IsTrue(img.RgbaPixels[center + 2] > 200);
    }

    /// <summary>驗證 LottieRenderer 可解析與渲染 Text 圖層 (ty=5)。</summary>
    [TestMethod]
    public void Given_LottieTextLayer_When_RenderFrameToImage_Then_DrawsNonTransparentTextPixels()
    {
        // Arrange
        string json = """
            {
              "fr":30,"ip":0,"op":30,"w":240,"h":100,"nm":"Txt",
              "layers":[
                {
                  "ind":1,"ty":5,"ip":0,"op":30,
                  "ks":{"o":{"a":0,"k":100},"r":{"a":0,"k":0},"p":{"a":0,"k":[20,65]},"a":{"a":0,"k":[0,0]},"s":{"a":0,"k":[100,100]}},
                  "t":{"d":{"k":[{"t":0,"s":{"t":"HI MORION","f":"Segoe UI","s":36,"j":0,"fc":[1,0.1,0.1,1]}}]} }
                }
              ]
            }
            """;
        LottieAnimation anim = LottieAnimation.Parse(json);

        // Act
        RgbaImage img = LottieRenderer.RenderFrameToImage(anim, 0f);

        // Assert
        Assert.IsTrue(CountVisiblePixels(img) > 50);
    }

    /// <summary>驗證 LottieRenderer 支援線性漸層填充 (gf, t=1) 與線性漸層描邊 (gs)。</summary>
    [TestMethod]
    public void Given_LottieGradientFillAndStroke_When_RenderFrameToImage_Then_DrawsMultiColorGradientPixels()
    {
        // Arrange
        string json = """
            {
              "fr":30,"ip":0,"op":30,"w":120,"h":120,"nm":"Grad",
              "layers":[
                {
                  "ind":1,"ty":4,"ip":0,"op":30,
                  "ks":{"o":{"a":0,"k":100},"r":{"a":0,"k":0},"p":{"a":0,"k":[60,60]},"a":{"a":0,"k":[0,0]},"s":{"a":0,"k":[100,100]}},
                  "shapes":[
                    {"ty":"rc","p":{"a":0,"k":[0,0]},"s":{"a":0,"k":[100,100]},"r":{"a":0,"k":0}},
                    {"ty":"gf","t":1,"s":{"a":0,"k":[-50,0]},"e":{"a":0,"k":[50,0]},"g":{"p":2,"k":{"a":0,"k":[0,1,0,0,1,0,0,1]}},"o":{"a":0,"k":100}},
                    {"ty":"gs","t":1,"s":{"a":0,"k":[-50,0]},"e":{"a":0,"k":[50,0]},"g":{"p":2,"k":{"a":0,"k":[0,0,1,0,1,1,1,0]}},"o":{"a":0,"k":100},"w":{"a":0,"k":6}}
                  ]
                }
              ]
            }
            """;
        LottieAnimation anim = LottieAnimation.Parse(json);

        // Act
        RgbaImage img = LottieRenderer.RenderFrameToImage(anim, 0f);

        // Assert
        int left = ((60 * 120) + 20) * 4;
        int right = ((60 * 120) + 100) * 4;
        Assert.IsTrue(img.RgbaPixels[left] > 180 && img.RgbaPixels[left + 2] < 80);
        Assert.IsTrue(img.RgbaPixels[right + 2] > 180 && img.RgbaPixels[right] < 80);
    }

    /// <summary>驗證 LottieRenderer 支援反相向量遮罩 (masksProperties inv=true) 挖空指定區域。</summary>
    [TestMethod]
    public void Given_LottieInvertedMask_When_RenderFrameToImage_Then_HidesPixelsInsideMaskHole()
    {
        // Arrange
        string json = """
            {
              "fr":30,"ip":0,"op":30,"w":100,"h":100,"nm":"Mask",
              "layers":[
                {
                  "ind":1,"ty":1,"ip":0,"op":30,"sc":"#ff0000","sw":100,"sh":100,
                  "ks":{"o":{"a":0,"k":100},"r":{"a":0,"k":0},"p":{"a":0,"k":[0,0]},"a":{"a":0,"k":[0,0]},"s":{"a":0,"k":[100,100]}},
                  "masksProperties":[
                    {"mode":"a","inv":true,"pt":{"a":0,"k":{"c":true,"v":[[25,25],[75,25],[75,75],[25,75]],"i":[[0,0],[0,0],[0,0],[0,0]],"o":[[0,0],[0,0],[0,0],[0,0]]}},"o":{"a":0,"k":100}}
                  ]
                }
              ]
            }
            """;
        LottieAnimation anim = LottieAnimation.Parse(json);

        // Act
        RgbaImage img = LottieRenderer.RenderFrameToImage(anim, 0f);

        // Assert
        int center = ((50 * 100) + 50) * 4;
        int outer = ((10 * 100) + 10) * 4;
        Assert.AreEqual(0, img.RgbaPixels[center + 3]);
        Assert.IsTrue(img.RgbaPixels[outer + 3] > 200);
    }

    /// <summary>驗證 LottieTrackMatteType.None 時不執行軌跡遮罩而完整顯示圖層內容。</summary>
    [TestMethod]
    public void Given_LottieTrackMatteNone_When_RenderFrameToImage_Then_DrawsFullUnmaskedLayer()
    {
        // Arrange
        LottieAnimation anim = LottieAnimation.Parse(BuildTrackMatteJson(tt: 0, matteColorHex: "#ffffff", matteHalf: true));

        // Act
        RgbaImage img = LottieRenderer.RenderFrameToImage(anim, 0f);

        // Assert
        int left = ((40 * 80) + 15) * 4;
        int right = ((40 * 80) + 65) * 4;
        Assert.IsTrue(img.RgbaPixels[left + 3] > 200);
        Assert.IsTrue(img.RgbaPixels[right + 3] > 200);
    }

    /// <summary>驗證 LottieTrackMatteType.Alpha (tt=1) 依遮罩圖層之 Alpha 不透明度裁剪內容圖層。</summary>
    [TestMethod]
    public void Given_LottieTrackMatteAlpha_When_RenderFrameToImage_Then_RevealsOnlyWhereMatteHasAlpha()
    {
        // Arrange
        LottieAnimation anim = LottieAnimation.Parse(BuildTrackMatteJson(tt: 1, matteColorHex: "#ffffff", matteHalf: true));

        // Act
        RgbaImage img = LottieRenderer.RenderFrameToImage(anim, 0f);

        // Assert
        int maskedArea = ((40 * 80) + 15) * 4;
        int unmaskedArea = ((40 * 80) + 65) * 4;
        Assert.AreEqual(0, img.RgbaPixels[maskedArea + 3]);
        Assert.IsTrue(img.RgbaPixels[unmaskedArea + 3] > 200);
    }

    /// <summary>驗證 LottieTrackMatteType.AlphaInverted (tt=2) 反向依遮罩圖層 Alpha 顯示內容圖層。</summary>
    [TestMethod]
    public void Given_LottieTrackMatteAlphaInverted_When_RenderFrameToImage_Then_RevealsWhereMatteIsTransparent()
    {
        // Arrange
        LottieAnimation anim = LottieAnimation.Parse(BuildTrackMatteJson(tt: 2, matteColorHex: "#ffffff", matteHalf: true));

        // Act
        RgbaImage img = LottieRenderer.RenderFrameToImage(anim, 0f);

        // Assert
        int revealed = ((40 * 80) + 15) * 4;
        int hidden = ((40 * 80) + 65) * 4;
        Assert.IsTrue(img.RgbaPixels[revealed + 3] > 200);
        Assert.AreEqual(0, img.RgbaPixels[hidden + 3]);
    }

    /// <summary>驗證 LottieTrackMatteType.Luma (tt=3) 依遮罩亮度高/低調節內容透明度。</summary>
    [TestMethod]
    public void Given_LottieTrackMatteLuma_When_RenderFrameToImage_Then_RevealsBrightMatteAndHidesBlackMatte()
    {
        // Arrange
        LottieAnimation anim = LottieAnimation.Parse(BuildTrackMatteJson(tt: 3, matteColorHex: "#000000", matteHalf: false));

        // Act
        RgbaImage img = LottieRenderer.RenderFrameToImage(anim, 0f);

        // Assert
        int center = ((40 * 80) + 40) * 4;
        Assert.AreEqual(0, img.RgbaPixels[center + 3]);
    }

    /// <summary>驗證 LottieTrackMatteType.LumaInverted (tt=4) 於黑色遮罩處完整保留內容圖層。</summary>
    [TestMethod]
    public void Given_LottieTrackMatteLumaInverted_When_RenderFrameToImage_Then_RevealsWhereMatteLumaIsZero()
    {
        // Arrange
        LottieAnimation anim = LottieAnimation.Parse(BuildTrackMatteJson(tt: 4, matteColorHex: "#000000", matteHalf: false));

        // Act
        RgbaImage img = LottieRenderer.RenderFrameToImage(anim, 0f);

        // Assert
        int center = ((40 * 80) + 40) * 4;
        Assert.IsTrue(img.RgbaPixels[center + 3] > 200);
    }

    /// <summary>驗證 LottieAnimation.Parse 傳入空白 JSON 時應拋出 ArgumentException（反向）。</summary>
    [TestMethod]
    public void Given_WhitespaceLottieJson_When_Parse_Then_ThrowsArgumentException()
    {
        // Arrange
        string emptyJson = "   ";

        // Act
        Action act = () => LottieAnimation.Parse(emptyJson);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    private static string BuildTrackMatteJson(int tt, string matteColorHex, bool matteHalf)
    {
        int xPos = matteHalf ? 40 : 0;
        int w = matteHalf ? 40 : 80;
        int td = tt == 0 ? 0 : 1;
        string matteLayer = tt == 0
            ? ""
            : $$$$"""{"ind":1,"ty":1,"td":{{{{td}}}},"ip":0,"op":30,"sc":"{{{{matteColorHex}}}}","sw":{{{{w}}}},"sh":80,"ks":{"o":{"a":0,"k":100},"r":{"a":0,"k":0},"p":{"a":0,"k":[{{{{xPos}}}},0]},"a":{"a":0,"k":[0,0]},"s":{"a":0,"k":[100,100]}}},""";
        return $$$$"""
            {
              "fr":30,"ip":0,"op":30,"w":80,"h":80,"nm":"TM",
              "layers":[
                {{{{matteLayer}}}}
                {"ind":2,"ty":1,"tt":{{{{tt}}}},"ip":0,"op":30,"sc":"#ff2020","sw":80,"sh":80,"ks":{"o":{"a":0,"k":100},"r":{"a":0,"k":0},"p":{"a":0,"k":[0,0]},"a":{"a":0,"k":[0,0]},"s":{"a":0,"k":[100,100]}}}
              ]
            }
            """;
    }

    private static int CountVisiblePixels(RgbaImage img)
    {
        int c = 0;
        for (int i = 3; i < img.RgbaPixels.Length; i += 4)
        {
            if (img.RgbaPixels[i] > 20) c++;
        }
        return c;
    }
}
