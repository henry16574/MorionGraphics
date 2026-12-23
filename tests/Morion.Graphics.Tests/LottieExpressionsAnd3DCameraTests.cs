using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Imaging;
using Morion.Graphics.Lottie;

namespace Morion.Graphics.Tests;

/// <summary>
/// Lottie After Effects JS 表達式引擎與 3D 相機／3D 圖層深度投影單元測試：
/// 涵蓋 <c>$bm_rt</c>、<c>wiggle</c>、<c>loopOut</c>（cycle / pingpong / offset / continue）、
/// <c>linear</c> / <c>ease</c> / <c>clamp</c>、<c>valueAtTime</c>、<c>thisComp</c> / <c>Math.*</c>、
/// 分離維度 (<c>"s": true</c>) 座標表達式、無窮迴圈步數防護、3D 攝影機（<c>ty: 13</c>）、畫家演算法 Z 排序與鏡頭後方剔除。
/// </summary>
[TestClass]
public sealed class LottieExpressionsAnd3DCameraTests
{
    private static string BuildSingleRectLottie(
        string posPropJson,
        string? rotationExprJson = null,
        float opFrames = 60f,
        int width = 120,
        int height = 80)
    {
        string rotBlock = rotationExprJson ?? """{ "a": 0, "k": 0 }""";
        return $$"""
        {
          "v": "5.7.0",
          "fr": 30,
          "ip": 0,
          "op": {{opFrames}},
          "w": {{width}},
          "h": {{height}},
          "layers": [
            {
              "ind": 1,
              "ty": 4,
              "nm": "Box",
              "ip": 0,
              "op": {{opFrames}},
              "ks": {
                "a": { "a": 0, "k": [0, 0] },
                "p": {{posPropJson}},
                "s": { "a": 0, "k": [100, 100] },
                "r": {{rotBlock}},
                "o": { "a": 0, "k": 100 }
              },
              "shapes": [
                {
                  "ty": "gr",
                  "it": [
                    { "ty": "rc", "p": { "a": 0, "k": [0, 0] }, "s": { "a": 0, "k": [20, 20] }, "r": { "a": 0, "k": 0 } },
                    { "ty": "fl", "c": { "a": 0, "k": [0.95, 0.15, 0.15, 1] }, "o": { "a": 0, "k": 100 } },
                    { "ty": "tr", "p": { "a": 0, "k": [0, 0] }, "a": { "a": 0, "k": [0, 0] }, "s": { "a": 0, "k": [100, 100] }, "r": { "a": 0, "k": 0 }, "o": { "a": 0, "k": 100 } }
                  ]
                }
              ]
            }
          ]
        }
        """;
    }

    private static (int pxX, int pxY, byte r, byte g, byte b, byte a) SamplePixel(RgbaImage img, int x, int y)
    {
        int cx = Math.Clamp(x, 0, img.Width - 1);
        int cy = Math.Clamp(y, 0, img.Height - 1);
        int o = ((cy * img.Width) + cx) * 4;
        return (cx, cy, img.RgbaPixels[o], img.RgbaPixels[o + 1], img.RgbaPixels[o + 2], img.RgbaPixels[o + 3]);
    }

    private static int FindRedCentroidX(RgbaImage img, int y)
    {
        long sumX = 0, count = 0;
        for (int x = 0; x < img.Width; x++)
        {
            int o = ((y * img.Width) + x) * 4;
            if (img.RgbaPixels[o] > 180 && img.RgbaPixels[o + 3] > 200)
            {
                sumX += x;
                count++;
            }
        }
        return count > 0 ? (int)(sumX / count) : -1;
    }

    /// <summary>驗證 $bm_rt 與 time 表達式可動態驅動圖層位置並於不同時間幀產生位移。</summary>
    [TestMethod]
    public void Given_LottieWithBmRtTimeExpression_When_RenderedAtFrame30_Then_ShiftsShapeRight()
    {
        // Arrange
        string json = BuildSingleRectLottie("""{ "a": 0, "k": [20, 40], "x": "$bm_rt = [value[0] + time * 60, value[1]];" }""");
        var anim = LottieAnimation.Parse(json);

        // Act
        RgbaImage f0 = LottieRenderer.RenderFrameToImage(anim, 0f);
        RgbaImage f30 = LottieRenderer.RenderFrameToImage(anim, 30f);

        // Assert
        int cx0 = FindRedCentroidX(f0, 40);
        int cx30 = FindRedCentroidX(f30, 40);
        Assert.IsTrue(cx0 is >= 18 and <= 22);
        Assert.IsTrue(cx30 is >= 78 and <= 82);
    }

    /// <summary>驗證 wiggle 表達式可於相同幀重現確定性偽隨機偏移且偏離靜態基準座標。</summary>
    [TestMethod]
    public void Given_LottieWithWiggleExpression_When_RenderedAtNonZeroFrame_Then_OffsetsDeterministically()
    {
        // Arrange
        string json = BuildSingleRectLottie("""{ "a": 0, "k": [60, 40], "x": "$bm_rt = wiggle(4, 24);" }""");
        string staticJson = BuildSingleRectLottie("""{ "a": 0, "k": [60, 40] }""");
        var anim = LottieAnimation.Parse(json);
        var staticAnim = LottieAnimation.Parse(staticJson);

        // Act
        RgbaImage pass1 = LottieRenderer.RenderFrameToImage(anim, 18f);
        RgbaImage pass2 = LottieRenderer.RenderFrameToImage(anim, 18f);
        RgbaImage staticRef = LottieRenderer.RenderFrameToImage(staticAnim, 18f);

        // Assert
        CollectionAssert.AreEqual(pass1.RgbaPixels, pass2.RgbaPixels);
        Assert.IsFalse(pass1.RgbaPixels.AsSpan().SequenceEqual(staticRef.RgbaPixels),
            "wiggle(4, 24) 應使影格 18 實際偏離靜態基準座標 [60, 40]。");
        byte[] diffProbe = pass1.RgbaPixels;
        bool hasColoredPixels = false;
        for (int i = 3; i < diffProbe.Length; i += 4)
        {
            if (diffProbe[i] > 200) { hasColoredPixels = true; break; }
        }
        Assert.IsTrue(hasColoredPixels);
    }

    /// <summary>驗證 loopOut("cycle") 表達式在超過最後關鍵影格後從頭循環重複動作。</summary>
    [TestMethod]
    public void Given_LottieWithLoopOutCycle_When_RenderedPastLastKeyframe_Then_WrapsToCycleStart()
    {
        // Arrange
        string posJson = """
            {
              "a": 1,
              "k": [
                { "t": 0, "s": [20, 40], "e": [80, 40] },
                { "t": 15, "s": [80, 40] }
              ],
              "x": "$bm_rt = loopOut('cycle');"
            }
            """;
        var anim = LottieAnimation.Parse(BuildSingleRectLottie(posJson, opFrames: 60f));

        // Act
        RgbaImage f20 = LottieRenderer.RenderFrameToImage(anim, 20f);

        // Assert: frame 20 wraps into frame 5 => 20 + (80-20)*(5/15) = 40
        int cx = FindRedCentroidX(f20, 40);
        Assert.IsTrue(cx is >= 36 and <= 44, $"Expected cycle cx near 40, got {cx}");
    }

    /// <summary>驗證 loopOut("pingpong") 表達式在超過最後關鍵影格後反向來回擺盪。</summary>
    [TestMethod]
    public void Given_LottieWithLoopOutPingPong_When_RenderedPastLastKeyframe_Then_ReversesBackTowardStart()
    {
        // Arrange
        string posJson = """
            {
              "a": 1,
              "k": [
                { "t": 0, "s": [20, 40], "e": [80, 40] },
                { "t": 15, "s": [80, 40] }
              ],
              "x": "$bm_rt = loopOut('pingpong');"
            }
            """;
        var anim = LottieAnimation.Parse(BuildSingleRectLottie(posJson, opFrames: 60f));

        // Act
        RgbaImage f20 = LottieRenderer.RenderFrameToImage(anim, 20f);

        // Assert: frame 20 steps 5 frames back from 80 => 80 - (80-20)*(5/15) = 60
        int cx = FindRedCentroidX(f20, 40);
        Assert.IsTrue(cx is >= 56 and <= 64, $"Expected pingpong cx near 60, got {cx}");
    }

    /// <summary>驗證 loopOut("offset") 表達式在每個循環累加前次起訖位移差。</summary>
    [TestMethod]
    public void Given_LottieWithLoopOutOffset_When_RenderedPastLastKeyframe_Then_AccumulatesDeltaPerCycle()
    {
        // Arrange
        string posJson = """
            {
              "a": 1,
              "k": [
                { "t": 0, "s": [20, 40], "e": [50, 40] },
                { "t": 15, "s": [50, 40] }
              ],
              "x": "$bm_rt = loopOut('offset');"
            }
            """;
        var anim = LottieAnimation.Parse(BuildSingleRectLottie(posJson, opFrames: 60f, width: 160));

        // Act
        RgbaImage f20 = LottieRenderer.RenderFrameToImage(anim, 20f);

        // Assert: frame 20 adds delta (+30) + frame 5 (30) => ~60
        int cx = FindRedCentroidX(f20, 40);
        Assert.IsTrue(cx is >= 56 and <= 64, $"Expected offset cx near 60, got {cx}");
    }

    /// <summary>驗證 loopOut("continue") 表達式在最後關鍵影格後維持離場速度線性延伸。</summary>
    [TestMethod]
    public void Given_LottieWithLoopOutContinue_When_RenderedPastLastKeyframe_Then_ExtrapolatesVelocity()
    {
        // Arrange
        string posJson = """
            {
              "a": 1,
              "k": [
                { "t": 0, "s": [20, 40], "e": [65, 40] },
                { "t": 15, "s": [65, 40] }
              ],
              "x": "$bm_rt = loopOut('continue');"
            }
            """;
        var anim = LottieAnimation.Parse(BuildSingleRectLottie(posJson, opFrames: 60f, width: 160));

        // Act
        RgbaImage f25 = LottieRenderer.RenderFrameToImage(anim, 25f);

        // Assert: velocity = +45 / 0.5s = +90/s => after +10/30s reaches ~95
        int cx = FindRedCentroidX(f25, 40);
        Assert.IsTrue(cx is >= 85 and <= 105, $"Expected continue cx near 95, got {cx}");
    }

    /// <summary>驗證 linear 與 clamp 內建表達式函式可正確插值並夾擠邊界值。</summary>
    [TestMethod]
    public void Given_LottieWithLinearAndClampExpression_When_RenderedAtMidpoint_Then_InterpolatesAndClamps()
    {
        // Arrange
        string posJson = """{ "a": 0, "k": [0, 40], "x": "$bm_rt = [clamp(linear(time, 0, 1, 20, 180), 20, 90), value[1]];" }""";
        var anim = LottieAnimation.Parse(BuildSingleRectLottie(posJson));

        // Act
        RgbaImage f30 = LottieRenderer.RenderFrameToImage(anim, 30f);

        // Assert: at time=1s linear gives 180 clamped to 90
        int cx = FindRedCentroidX(f30, 40);
        Assert.IsTrue(cx is >= 87 and <= 93, $"Expected clamped cx=90, got {cx}");
    }

    /// <summary>驗證 ease、valueAtTime、thisComp.width 與 Math.sin 組合表達式可正確求值。</summary>
    [TestMethod]
    public void Given_LottieWithValueAtTimeAndMathAndThisComp_When_Rendered_Then_ComputesCombinedPosition()
    {
        // Arrange
        string posJson = """
            {
              "a": 1,
              "k": [
                { "t": 0, "s": [10, 40], "e": [100, 40] },
                { "t": 30, "s": [100, 40] }
              ],
              "x": "$bm_rt = [thisComp.width * 0.5 + Math.sin(Math.PI / 2) * 15, valueAtTime(0)[1]];"
            }
            """;
        var anim = LottieAnimation.Parse(BuildSingleRectLottie(posJson, width: 120));

        // Act
        RgbaImage f15 = LottieRenderer.RenderFrameToImage(anim, 15f);

        // Assert: 120*0.5 + 15 = 75
        int cx = FindRedCentroidX(f15, 40);
        Assert.IsTrue(cx is >= 72 and <= 78, $"Expected cx near 75, got {cx}");
    }

    /// <summary>驗證分離維度位置 ("s": true) 中獨立 X 軸表達式能正確驅動圖層水平移動。</summary>
    [TestMethod]
    public void Given_SplitDimensionPositionWithXExpression_When_Rendered_Then_EvaluatesAxisIndependently()
    {
        // Arrange
        string splitPos = """
            {
              "s": true,
              "x": { "a": 0, "k": 25, "x": "$bm_rt = value + time * 55;" },
              "y": { "a": 0, "k": 40 }
            }
            """;
        var anim = LottieAnimation.Parse(BuildSingleRectLottie(splitPos));

        // Act
        RgbaImage f30 = LottieRenderer.RenderFrameToImage(anim, 30f);

        // Assert: at time=1s, X = 25 + 55 = 80
        int cx = FindRedCentroidX(f30, 40);
        Assert.IsTrue(cx is >= 77 and <= 83, $"Expected split X near 80, got {cx}");
    }

    /// <summary>驗證無窮迴圈表達式在觸及 MaxSteps 上限後會安全中止並回退至原始靜態關鍵影格值。</summary>
    [TestMethod]
    public void Given_InfiniteLoopExpression_When_Rendered_Then_AbortsSafelyAndFallsBackToBaseValue()
    {
        // Arrange
        string infiniteExpr = """{ "a": 0, "k": [35, 40], "x": "while (true) { $bm_rt = [99, 40]; }" }""";
        var anim = LottieAnimation.Parse(BuildSingleRectLottie(infiniteExpr));

        // Act
        RgbaImage img = LottieRenderer.RenderFrameToImage(anim, 10f);

        // Assert
        int cx = FindRedCentroidX(img, 40);
        Assert.IsTrue(cx is >= 32 and <= 38, $"Expected fallback base cx=35, got {cx}");
    }

    /// <summary>驗證 Lottie 3D 相機 (ty=13) 與多 3D 圖層 (ddd=1) 依據畫家演算法深度 Z 由遠至近排序遮擋。</summary>
    [TestMethod]
    public void Given_CameraAndOverlapping3DLayers_When_Rendered_Then_PainterSortDrawsCloserZLayerOnTop()
    {
        // Arrange: Layer ind=1 is Red at further z=+120, Layer ind=2 is Blue at closer z=-80.
        // In 2D ind=1 draws on top, so Blue winning at (80,60) proves 3D camera + depth Z sorting!
        const string json = """
        {
          "v": "5.7.0",
          "fr": 30,
          "ip": 0,
          "op": 30,
          "w": 160,
          "h": 120,
          "layers": [
            {
              "ind": 1,
              "ty": 4,
              "ddd": 1,
              "nm": "FarRed",
              "ip": 0,
              "op": 30,
              "ks": {
                "a": { "a": 0, "k": [0, 0, 0] },
                "p": { "a": 0, "k": [80, 60, 120] },
                "s": { "a": 0, "k": [100, 100, 100] }
              },
              "shapes": [
                {
                  "ty": "gr",
                  "it": [
                    { "ty": "rc", "p": { "a": 0, "k": [0, 0] }, "s": { "a": 0, "k": [80, 80] }, "r": { "a": 0, "k": 0 } },
                    { "ty": "fl", "c": { "a": 0, "k": [0.95, 0.1, 0.1, 1] }, "o": { "a": 0, "k": 100 } },
                    { "ty": "tr", "p": { "a": 0, "k": [0, 0] }, "a": { "a": 0, "k": [0, 0] }, "s": { "a": 0, "k": [100, 100] }, "r": { "a": 0, "k": 0 }, "o": { "a": 0, "k": 100 } }
                  ]
                }
              ]
            },
            {
              "ind": 2,
              "ty": 4,
              "ddd": 1,
              "nm": "NearBlue",
              "ip": 0,
              "op": 30,
              "ks": {
                "a": { "a": 0, "k": [0, 0, 0] },
                "p": { "a": 0, "k": [80, 60, -80] },
                "s": { "a": 0, "k": [100, 100, 100] }
              },
              "shapes": [
                {
                  "ty": "gr",
                  "it": [
                    { "ty": "rc", "p": { "a": 0, "k": [0, 0] }, "s": { "a": 0, "k": [50, 50] }, "r": { "a": 0, "k": 0 } },
                    { "ty": "fl", "c": { "a": 0, "k": [0.1, 0.25, 0.95, 1] }, "o": { "a": 0, "k": 100 } },
                    { "ty": "tr", "p": { "a": 0, "k": [0, 0] }, "a": { "a": 0, "k": [0, 0] }, "s": { "a": 0, "k": [100, 100] }, "r": { "a": 0, "k": 0 }, "o": { "a": 0, "k": 100 } }
                  ]
                }
              ]
            },
            {
              "ind": 3,
              "ty": 13,
              "nm": "MainCamera",
              "ip": 0,
              "op": 30,
              "pe": 400,
              "ks": {
                "a": { "a": 0, "k": [80, 60, 0] },
                "p": { "a": 0, "k": [80, 60, -400] }
              }
            }
          ]
        }
        """;
        var anim = LottieAnimation.Parse(json);

        // Act
        RgbaImage img = LottieRenderer.RenderFrameToImage(anim, 0f);

        // Assert
        (_, _, byte r, _, byte b, byte a) = SamplePixel(img, 80, 60);
        Assert.AreEqual(255, a);
        Assert.IsTrue(b > r + 120, $"Expected closer Blue in front at center, got R={r}, B={b}");
    }

    /// <summary>驗證 3D 圖層繞 Y 軸旋轉時產生真實透視縮短效應且能完整光柵化。</summary>
    [TestMethod]
    public void Given_3DLayerWithYRotation_When_RenderedThroughCamera_Then_ForeshortensHorizontalExtent()
    {
        // Arrange
        static string BuildRotated(float ry) => $$"""
        {
          "v": "5.7.0", "fr": 30, "ip": 0, "op": 30, "w": 160, "h": 120,
          "layers": [
            {
              "ind": 1, "ty": 4, "ddd": 1, "ip": 0, "op": 30,
              "ks": {
                "a": { "a": 0, "k": [0, 0, 0] },
                "p": { "a": 0, "k": [80, 60, 0] },
                "s": { "a": 0, "k": [100, 100, 100] },
                "ry": { "a": 0, "k": {{ry}} }
              },
              "shapes": [{
                "ty": "gr",
                "it": [
                  { "ty": "rc", "p": { "a": 0, "k": [0, 0] }, "s": { "a": 0, "k": [80, 60] }, "r": { "a": 0, "k": 0 } },
                  { "ty": "fl", "c": { "a": 0, "k": [0.9, 0.2, 0.2, 1] }, "o": { "a": 0, "k": 100 } },
                  { "ty": "tr", "p": { "a": 0, "k": [0, 0] }, "a": { "a": 0, "k": [0, 0] }, "s": { "a": 0, "k": [100, 100] }, "r": { "a": 0, "k": 0 }, "o": { "a": 0, "k": 100 } }
                ]
              }]
            },
            { "ind": 2, "ty": 13, "ip": 0, "op": 30, "pe": 300, "ks": { "a": { "a": 0, "k": [80, 60, 0] }, "p": { "a": 0, "k": [80, 60, -300] } } }
          ]
        }
        """;
        var flatAnim = LottieAnimation.Parse(BuildRotated(0f));
        var tiltedAnim = LottieAnimation.Parse(BuildRotated(60f));

        // Act
        RgbaImage flatImg = LottieRenderer.RenderFrameToImage(flatAnim, 0f);
        RgbaImage tiltedImg = LottieRenderer.RenderFrameToImage(tiltedAnim, 0f);

        // Assert
        int CountLit(RgbaImage im)
        {
            int c = 0;
            for (int x = 0; x < im.Width; x++)
                if (im.RgbaPixels[(((60 * im.Width) + x) * 4) + 3] > 200) c++;
            return c;
        }
        int flatWidth = CountLit(flatImg);
        int tiltedWidth = CountLit(tiltedImg);
        Assert.IsTrue(flatWidth >= 70);
        Assert.IsTrue(tiltedWidth > 10 && tiltedWidth < flatWidth - 20);
    }

    /// <summary>驗證位於攝影機視點後方的 3D 圖層會被正確剔除而不致產生錯亂負投影。</summary>
    [TestMethod]
    public void Given_3DLayerBehindCamera_When_Rendered_Then_LayerIsCulled()
    {
        // Arrange: Camera eye at z=-300 looking at z=0, Layer at z=-500 (behind camera)
        const string json = """
        {
          "v": "5.7.0", "fr": 30, "ip": 0, "op": 30, "w": 120, "h": 120,
          "layers": [
            {
              "ind": 1, "ty": 4, "ddd": 1, "ip": 0, "op": 30,
              "ks": { "a": { "a": 0, "k": [0, 0, 0] }, "p": { "a": 0, "k": [60, 60, -500] } },
              "shapes": [{
                "ty": "gr",
                "it": [
                  { "ty": "rc", "p": { "a": 0, "k": [0, 0] }, "s": { "a": 0, "k": [60, 60] }, "r": { "a": 0, "k": 0 } },
                  { "ty": "fl", "c": { "a": 0, "k": [1, 0, 0, 1] }, "o": { "a": 0, "k": 100 } },
                  { "ty": "tr", "p": { "a": 0, "k": [0, 0] }, "a": { "a": 0, "k": [0, 0] }, "s": { "a": 0, "k": [100, 100] }, "r": { "a": 0, "k": 0 }, "o": { "a": 0, "k": 100 } }
                ]
              }]
            },
            { "ind": 2, "ty": 13, "ip": 0, "op": 30, "pe": 300, "ks": { "a": { "a": 0, "k": [60, 60, 0] }, "p": { "a": 0, "k": [60, 60, -300] } } }
          ]
        }
        """;
        var anim = LottieAnimation.Parse(json);

        // Act
        RgbaImage img = LottieRenderer.RenderFrameToImage(anim, 0f);

        // Assert
        (_, _, _, _, _, byte alpha) = SamplePixel(img, 60, 60);
        Assert.AreEqual(0, alpha);
    }
}
