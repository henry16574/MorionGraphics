using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Filters;
using Morion.Graphics.Imaging;
using Morion.Graphics.Layers;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Tests;

/// <summary>驗證即時 LayerPaint 遮罩/剪裁遮罩、LayerCompositor 多圖層合成、LayerAdjustmentEvaluator 全分支與 LayerEffectsRenderer 全樣式。</summary>
[TestClass]
public sealed class LayerPaintMaskAndCompositingTests
{
    private static RgbaImage CreateSolidImage(int w, int h, Color c)
    {
        byte[] buf = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            buf[i * 4] = c.R;
            buf[(i * 4) + 1] = c.G;
            buf[(i * 4) + 2] = c.B;
            buf[(i * 4) + 3] = c.A;
        }
        return new RgbaImage(w, h, buf, c.A < 255);
    }

    /// <summary>驗證 LayerPaint.Mask 使用 Alpha 通道與 InvertMask 時正確遮蔽指定半邊區域。</summary>
    [TestMethod]
    public void Given_LayerPaintWithInvertedAlphaMask_When_Rendered_Then_MasksLeftHalfAndRevealsRightHalf()
    {
        // Arrange
        byte[] maskPx = new byte[20 * 10 * 4];
        for (int y = 0; y < 10; y++)
            for (int x = 0; x < 10; x++)
                maskPx[(((y * 20) + x) * 4) + 3] = 255;
        var mask = new RgbaImage(20, 10, maskPx, true);
        using var surface = GraphicsSurface.CreateSoftware(20, 10);

        // Act
        surface.Draw(canvas =>
        {
            canvas.Clear(Color.Black);
            using (canvas.SaveLayer(paint: new LayerPaint { Mask = mask, MaskChannel = LayerMaskChannel.Alpha, InvertMask = true }))
            {
                canvas.FillRect(new RectF(0, 0, 20, 10), Color.Rgb(255, 0, 0));
            }
        });
        RgbaImage snap = surface.Snapshot();

        // Assert
        Assert.AreEqual(0, snap.RgbaPixels[((5 * 20) + 4) * 4]);
        Assert.AreEqual(255, snap.RgbaPixels[((5 * 20) + 15) * 4]);
    }

    /// <summary>驗證 LayerPaint.Mask 使用 Luminance 通道時依像素亮度決定遮罩透明度。</summary>
    [TestMethod]
    public void Given_LayerPaintWithLuminanceMask_When_Rendered_Then_UsesPixelLuminance()
    {
        // Arrange
        byte[] maskPx = new byte[20 * 10 * 4];
        for (int y = 0; y < 10; y++)
        {
            for (int x = 0; x < 20; x++)
            {
                int bi = ((y * 20) + x) * 4;
                byte lum = x < 10 ? (byte)0 : (byte)255;
                maskPx[bi] = maskPx[bi + 1] = maskPx[bi + 2] = lum;
                maskPx[bi + 3] = 255;
            }
        }
        var mask = new RgbaImage(20, 10, maskPx, false);
        using var surface = GraphicsSurface.CreateSoftware(20, 10);

        // Act
        surface.Draw(canvas =>
        {
            canvas.Clear(Color.Black);
            using (canvas.SaveLayer(paint: new LayerPaint { Mask = mask, MaskChannel = LayerMaskChannel.Luminance }))
            {
                canvas.FillRect(new RectF(0, 0, 20, 10), Color.Rgb(0, 255, 0));
            }
        });
        RgbaImage snap = surface.Snapshot();

        // Assert
        Assert.AreEqual(0, snap.RgbaPixels[(((5 * 20) + 4) * 4) + 1]);
        Assert.AreEqual(255, snap.RgbaPixels[(((5 * 20) + 15) * 4) + 1]);
    }

    /// <summary>驗證 LayerPaint.ClipToDestinationAlpha 僅在既有不透明像素內繪製且不改變原 Alpha。</summary>
    [TestMethod]
    public void Given_ClipToDestinationAlpha_When_Rendered_Then_ClipsToBaseAlphaOnly()
    {
        // Arrange
        using var surface = GraphicsSurface.CreateSoftware(20, 10);

        // Act
        surface.Draw(canvas =>
        {
            canvas.Clear(Color.Transparent);
            canvas.FillRect(new RectF(0, 0, 10, 10), Color.Rgb(255, 0, 0));
            using (canvas.SaveLayer(paint: new LayerPaint { ClipToDestinationAlpha = true }))
            {
                canvas.FillRect(new RectF(0, 0, 20, 10), Color.Rgb(0, 0, 255));
            }
        });
        RgbaImage snap = surface.Snapshot();

        // Assert
        Assert.AreEqual(255, snap.RgbaPixels[(((5 * 20) + 4) * 4) + 2]);
        Assert.AreEqual(255, snap.RgbaPixels[(((5 * 20) + 4) * 4) + 3]);
        Assert.AreEqual(0, snap.RgbaPixels[(((5 * 20) + 15) * 4) + 3]);
    }

    /// <summary>驗證 LayeredDocument 之 ClipToBelow 剪裁遮罩鏈僅套用於基底圖層不透明範圍。</summary>
    [TestMethod]
    public void Given_ClippedFillLayerOverRasterBase_When_Composited_Then_RespectsBaseSilhouette()
    {
        // Arrange
        var doc = new LayeredDocument(20, 10, Color.Transparent);
        RasterLayer baseLayer = doc.AddRasterLayer("Base");
        RasterLayerEditor.FillSelection(baseLayer, Color.Rgb(255, 0, 0), SelectionMask.FromRect(20, 10, new RectI(0, 0, 10, 10)));
        FillLayer clipped = doc.AddFillLayer(Color.Rgb(0, 255, 0), "Clip");
        clipped.ClipToBelow = true;

        // Act
        RgbaImage comp = doc.Composite();

        // Assert
        Assert.AreEqual(255, comp.RgbaPixels[(((5 * 20) + 5) * 4) + 1]);
        Assert.AreEqual(0, comp.RgbaPixels[(((5 * 20) + 15) * 4) + 3]);
    }

    /// <summary>驗證 Isolated 群組與 PassThrough 群組在 Multiply 混合模式上的行為差異。</summary>
    [TestMethod]
    public void Given_PassThroughVsIsolatedGroup_When_ChildUsesMultiply_Then_ProducesExpectedDifference()
    {
        // Arrange
        var passDoc = new LayeredDocument(10, 10, Color.Rgb(200, 100, 50));
        GroupLayer passGrp = passDoc.AddGroupLayer("PT", GroupBlendMode.PassThrough);
        FillLayer passChild = passDoc.AddFillLayer(Color.Rgb(128, 128, 128), "Mul", passGrp);
        passChild.BlendMode = BlendMode.Multiply;

        var isoDoc = new LayeredDocument(10, 10, Color.Rgb(200, 100, 50));
        GroupLayer isoGrp = isoDoc.AddGroupLayer("ISO", GroupBlendMode.Isolated);
        FillLayer isoChild = isoDoc.AddFillLayer(Color.Rgb(128, 128, 128), "Mul", isoGrp);
        isoChild.BlendMode = BlendMode.Multiply;

        // Act
        RgbaImage passImg = passDoc.Composite();
        RgbaImage isoImg = isoDoc.Composite();

        // Assert (W3C Multiply: PassThrough multiplies against bg R=200 -> ~100; Isolated blends onto transparent -> gray 128, then SrcOver onto bg -> 128)
        Assert.IsTrue(passImg.RgbaPixels[0] >= 98 && passImg.RgbaPixels[0] <= 102);
        Assert.AreEqual(128, isoImg.RgbaPixels[0]);
    }

    /// <summary>驗證向量遮罩搭配髒矩形局部合成可精準限制輸出更新範圍。</summary>
    [TestMethod]
    public void Given_VectorMaskAndDirtyRect_When_Composited_Then_UpdatesOnlyInsideDirtyRectAndMask()
    {
        // Arrange
        var doc = new LayeredDocument(20, 20, Color.Transparent);
        FillLayer fill = doc.AddFillLayer(Color.Rgb(0, 200, 255), "Fill");
        var vp = new VectorPath();
        vp.AddRect(new RectF(5, 5, 10, 10));
        fill.Mask = new LayerMask { VectorMask = vp };

        // Act
        RgbaImage comp = doc.Composite(new RectI(0, 0, 10, 10));

        // Assert
        Assert.AreEqual(255, comp.RgbaPixels[(((7 * 20) + 7) * 4) + 3]);
        Assert.AreEqual(0, comp.RgbaPixels[(((12 * 20) + 12) * 4) + 3]);
        Assert.AreEqual(0, comp.RgbaPixels[(((2 * 20) + 2) * 4) + 3]);
    }

    #region LayerAdjustmentEvaluator Switch 全分支獨立測試

    /// <summary>驗證 BrightnessContrast 調整可提高像素亮度。</summary>
    [TestMethod]
    public void Given_BrightnessContrastAdjustment_When_Applied_Then_IncreasesBrightness()
    {
        // Arrange
        byte[] buf = CreateSolidImage(4, 4, Color.Rgb(100, 100, 100)).RgbaPixels;

        // Act
        LayerAdjustmentEvaluator.Apply(buf, 4, 4, LayerAdjustment.CreateBrightnessContrast(0.2f, 0f));

        // Assert
        Assert.IsTrue(buf[0] > 140);
    }

    /// <summary>驗證 Exposure 調整（+1 EV）可使亮度倍增。</summary>
    [TestMethod]
    public void Given_ExposureAdjustment_When_Applied_Then_DoublesLinearRgb()
    {
        // Arrange
        byte[] buf = CreateSolidImage(4, 4, Color.Rgb(64, 64, 64)).RgbaPixels;

        // Act
        LayerAdjustmentEvaluator.Apply(buf, 4, 4, LayerAdjustment.CreateExposure(1f));

        // Assert
        Assert.IsTrue(buf[0] >= 126 && buf[0] <= 130);
    }

    /// <summary>驗證 HueSaturationLightness 調整可將紅色旋轉色相至綠色。</summary>
    [TestMethod]
    public void Given_HslAdjustment_When_HueRotated120Degrees_Then_ShiftsRedToGreen()
    {
        // Arrange
        byte[] buf = CreateSolidImage(4, 4, Color.Rgb(255, 0, 0)).RgbaPixels;

        // Act
        LayerAdjustmentEvaluator.Apply(buf, 4, 4, LayerAdjustment.CreateHsl(120f, 0f, 0f));

        // Assert
        Assert.IsTrue(buf[1] > 240 && buf[0] < 15);
    }

    /// <summary>驗證 Levels 調整可將輸入範圍重新對應至輸出範圍。</summary>
    [TestMethod]
    public void Given_LevelsAdjustment_When_Applied_Then_RemapsToneValues()
    {
        // Arrange
        byte[] buf = CreateSolidImage(4, 4, Color.Rgb(128, 128, 128)).RgbaPixels;

        // Act
        LayerAdjustmentEvaluator.Apply(buf, 4, 4, LayerAdjustment.CreateLevels(0f, 1f, 0.5f, 0f, 1f));

        // Assert
        Assert.AreEqual(255, buf[0]);
    }

    /// <summary>驗證 Invert 調整可反轉 RGB 同時保留 Alpha。</summary>
    [TestMethod]
    public void Given_InvertAdjustment_When_Applied_Then_InvertsRgbAndPreservesAlpha()
    {
        // Arrange
        byte[] buf = CreateSolidImage(4, 4, Color.Rgba(50, 100, 200, 180)).RgbaPixels;

        // Act
        LayerAdjustmentEvaluator.Apply(buf, 4, 4, LayerAdjustment.CreateInvert());

        // Assert
        Assert.AreEqual(205, buf[0]);
        Assert.AreEqual(155, buf[1]);
        Assert.AreEqual(55, buf[2]);
        Assert.AreEqual(180, buf[3]);
    }

    /// <summary>驗證 Posterize 調整可量化色彩階數。</summary>
    [TestMethod]
    public void Given_PosterizeAdjustment_When_TwoLevels_Then_SnapsToZeroOr255()
    {
        // Arrange
        byte[] buf = CreateSolidImage(4, 4, Color.Rgb(60, 200, 120)).RgbaPixels;

        // Act
        LayerAdjustmentEvaluator.Apply(buf, 4, 4, LayerAdjustment.CreatePosterize(2));

        // Assert
        Assert.AreEqual(0, buf[0]);
        Assert.AreEqual(255, buf[1]);
    }

    /// <summary>驗證 Threshold 調整可依亮度二值化像素。</summary>
    [TestMethod]
    public void Given_ThresholdAdjustment_When_AboveAndBelowCutoff_Then_OutputsBlackOrWhite()
    {
        // Arrange
        byte[] buf = CreateSolidImage(2, 1, Color.Rgb(200, 200, 200)).RgbaPixels;
        buf[4] = buf[5] = buf[6] = 40;

        // Act
        LayerAdjustmentEvaluator.Apply(buf, 2, 1, LayerAdjustment.CreateThreshold(0.5f));

        // Assert
        Assert.AreEqual(255, buf[0]);
        Assert.AreEqual(0, buf[4]);
    }

    /// <summary>驗證 ColorBalance 調整可針對中間調增加紅通道。</summary>
    [TestMethod]
    public void Given_ColorBalanceAdjustment_When_MidtoneRedIncreased_Then_BoostsRedChannel()
    {
        // Arrange
        byte[] buf = CreateSolidImage(4, 4, Color.Rgb(128, 128, 128)).RgbaPixels;

        // Act
        LayerAdjustmentEvaluator.Apply(buf, 4, 4, LayerAdjustment.CreateColorBalance(midR: 0.25f));

        // Assert
        Assert.IsTrue(buf[0] > buf[1]);
    }

    /// <summary>驗證 CustomColorFilter 調整可正確執行自訂 ColorFilter。</summary>
    [TestMethod]
    public void Given_CustomColorFilterAdjustment_When_Applied_Then_AppliesFilterResult()
    {
        // Arrange
        byte[] buf = CreateSolidImage(4, 4, Color.Rgb(255, 255, 255)).RgbaPixels;
        ColorFilter tint = ColorFilter.CreateBlendMode(Color.Rgb(0, 128, 255), BlendMode.Modulate);

        // Act
        LayerAdjustmentEvaluator.Apply(buf, 4, 4, LayerAdjustment.CreateColorFilter(tint));

        // Assert
        Assert.AreEqual(0, buf[0]);
        Assert.AreEqual(255, buf[2]);
    }

    /// <summary>驗證 CustomImageFilter 調整可正確套用自訂影像濾鏡。</summary>
    [TestMethod]
    public void Given_CustomImageFilterAdjustment_When_Applied_Then_ProcessesImage()
    {
        // Arrange
        byte[] buf = CreateSolidImage(5, 5, Color.Black).RgbaPixels;
        int center = ((2 * 5) + 2) * 4;
        buf[center] = buf[center + 1] = buf[center + 2] = 255;

        // Act
        LayerAdjustmentEvaluator.Apply(buf, 5, 5, LayerAdjustment.CreateImageFilter(ImageFilter.CreateBlur(1f, 1f)));

        // Assert
        Assert.IsTrue(buf[center] < 255);
        Assert.IsTrue(buf[(((2 * 5) + 1) * 4)] > 0);
    }

    /// <summary>驗證未定義之 LayerAdjustmentKind 列舉值會拋出 ArgumentOutOfRangeException（Default 防禦）。</summary>
    [TestMethod]
    public void Given_UndefinedAdjustmentKind_When_Applied_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        byte[] buf = CreateSolidImage(2, 2, Color.White).RgbaPixels;
        var invalid = new LayerAdjustment { Kind = (LayerAdjustmentKind)250 };

        // Act
        Action act = () => LayerAdjustmentEvaluator.Apply(buf, 2, 2, invalid);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    #endregion

    #region LayerEffectsRenderer 樣式與描邊位置獨立測試

    /// <summary>驗證 DropShadow 會在圖層偏移下方產生陰影像素。</summary>
    [TestMethod]
    public void Given_DropShadowEffect_When_Rendered_Then_DrawsShadowPixelsBelowShape()
    {
        // Arrange
        var img = new byte[20 * 20 * 4];
        for (int y = 5; y < 10; y++)
            for (int x = 5; x < 10; x++)
            {
                int bi = ((y * 20) + x) * 4;
                img[bi] = 255; img[bi + 3] = 255;
            }
        var fx = new LayerEffects { DropShadow = new LayerDropShadowEffect(OffsetX: 3, OffsetY: 3, BlurRadius: 0, Color: Color.Rgba(0, 0, 0, 180)) };

        // Act
        byte[] res = LayerEffectsRenderer.Apply(img, 20, 20, fx);

        // Assert
        Assert.IsTrue(res[(((11 * 20) + 11) * 4) + 3] > 0);
    }

    /// <summary>驗證 Outside 描邊會在圖層輪廓外側產生像素且不覆蓋原本內部像素。</summary>
    [TestMethod]
    public void Given_OutsideStrokeEffect_When_Rendered_Then_DrawsStrokeOutsideShape()
    {
        // Arrange
        var img = new byte[20 * 20 * 4];
        for (int y = 6; y < 14; y++)
            for (int x = 6; x < 14; x++)
            {
                int bi = ((y * 20) + x) * 4;
                img[bi] = 255; img[bi + 3] = 255;
            }
        var fx = new LayerEffects { Stroke = new LayerStrokeEffect(Width: 2, Color: Color.Rgb(0, 255, 0), Position: LayerStrokePosition.Outside) };

        // Act
        byte[] res = LayerEffectsRenderer.Apply(img, 20, 20, fx);

        // Assert
        Assert.AreEqual(255, res[(((10 * 20) + 5) * 4) + 1]);
        Assert.AreEqual(255, res[(((10 * 20) + 10) * 4)]);
    }

    /// <summary>驗證 Inside 描邊僅在圖層內部邊緣產生像素。</summary>
    [TestMethod]
    public void Given_InsideStrokeEffect_When_Rendered_Then_DrawsStrokeInsideEdgeOnly()
    {
        // Arrange
        var img = new byte[20 * 20 * 4];
        for (int y = 6; y < 14; y++)
            for (int x = 6; x < 14; x++)
            {
                int bi = ((y * 20) + x) * 4;
                img[bi] = 255; img[bi + 3] = 255;
            }
        var fx = new LayerEffects { Stroke = new LayerStrokeEffect(Width: 2, Color: Color.Rgb(0, 0, 255), Position: LayerStrokePosition.Inside) };

        // Act
        byte[] res = LayerEffectsRenderer.Apply(img, 20, 20, fx);

        // Assert
        Assert.AreEqual(255, res[(((6 * 20) + 10) * 4) + 2]);
        Assert.AreEqual(0, res[(((5 * 20) + 10) * 4) + 3]);
    }

    /// <summary>驗證 Center 描邊同時覆蓋輪廓內外兩側。</summary>
    [TestMethod]
    public void Given_CenterStrokeEffect_When_Rendered_Then_DrawsStrokeAcrossBoundary()
    {
        // Arrange
        var img = new byte[20 * 20 * 4];
        for (int y = 6; y < 14; y++)
            for (int x = 6; x < 14; x++)
            {
                int bi = ((y * 20) + x) * 4;
                img[bi] = 255; img[bi + 3] = 255;
            }
        var fx = new LayerEffects { Stroke = new LayerStrokeEffect(Width: 2, Color: Color.Rgb(255, 255, 0), Position: LayerStrokePosition.Center) };

        // Act
        byte[] res = LayerEffectsRenderer.Apply(img, 20, 20, fx);

        // Assert
        Assert.AreEqual(255, res[(((5 * 20) + 10) * 4) + 1]);
        Assert.AreEqual(255, res[(((6 * 20) + 10) * 4) + 1]);
    }

    /// <summary>驗證 ColorOverlay 樣式能正確覆蓋圖層不透明像素色彩。</summary>
    [TestMethod]
    public void Given_ColorOverlayEffect_When_Rendered_Then_TintsOpaquePixels()
    {
        // Arrange
        var img = CreateSolidImage(6, 6, Color.Rgb(255, 0, 0)).RgbaPixels;
        var fx = new LayerEffects { ColorOverlay = new LayerColorOverlayEffect(Color.Rgb(0, 128, 255), 1f, BlendMode.SrcOver) };

        // Act
        byte[] res = LayerEffectsRenderer.Apply(img, 6, 6, fx);

        // Assert
        Assert.AreEqual(0, res[0]);
        Assert.AreEqual(128, res[1]);
        Assert.AreEqual(255, res[2]);
    }

    /// <summary>驗證 OuterGlow 與 InnerGlow 皆會產生發光渲染像素。</summary>
    [TestMethod]
    public void Given_OuterAndInnerGlowEffects_When_Rendered_Then_ModifiesBoundaryPixels()
    {
        // Arrange
        var img = new byte[20 * 20 * 4];
        for (int y = 6; y < 14; y++)
            for (int x = 6; x < 14; x++)
            {
                int bi = ((y * 20) + x) * 4;
                img[bi] = 20; img[bi + 1] = 20; img[bi + 2] = 20; img[bi + 3] = 255;
            }
        var fx = new LayerEffects
        {
            OuterGlow = new LayerGlowEffect(Radius: 3, Intensity: 1f, Color: Color.Rgb(56, 189, 248)),
            InnerGlow = new LayerGlowEffect(Radius: 3, Intensity: 1f, Color: Color.Rgb(255, 255, 255))
        };

        // Act
        byte[] res = LayerEffectsRenderer.Apply(img, 20, 20, fx);

        // Assert
        Assert.IsTrue(res[(((4 * 20) + 10) * 4) + 3] > 0);
        Assert.IsTrue(res[(((6 * 20) + 10) * 4)] > 20);
    }

    #endregion
}
