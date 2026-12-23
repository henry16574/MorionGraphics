using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Drawing;
using Morion.Graphics.Filters;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;
using NSubstitute;

namespace Morion.Graphics.Tests;

/// <summary>驗證著色器（SkSL／漸層／噪點）、29 種混色模式、Color/Mask/ImageFilter、SaveLayer 與進階圖元的單元測試。</summary>
[TestClass]
public sealed class ShadersBlendFiltersAndLayersTests
{
    /// <summary>驗證 29 種 BlendMode 全部能在 PixelBlender 執行無誤且產生合理位元組輸出。</summary>
    [TestMethod]
    public void Given_All29BlendModes_When_BlendingColors_Then_AllExecuteWithoutException()
    {
        // Arrange
        BlendMode[] modes = Enum.GetValues<BlendMode>();
        var src = new ColorF(0.7f, 0.35f, 0.85f, 0.8f);
        var dst = new ColorF(0.24f, 0.55f, 0.78f, 1.0f);

        // Act
        var results = modes.ToDictionary(m => m, m => PixelBlender.Blend(dst, src, m));

        // Assert
        Assert.AreEqual(29, modes.Length);
        foreach ((BlendMode mode, ColorF c) in results)
        {
            Assert.IsTrue(
                float.IsFinite(c.R) && float.IsFinite(c.G) && float.IsFinite(c.B) && float.IsFinite(c.A) &&
                c.A >= 0f && c.A <= 1.001f,
                $"BlendMode.{mode} produced invalid color ({c.R}, {c.G}, {c.B}, {c.A}).");
        }
        Assert.AreEqual(0f, results[BlendMode.Clear].A, 1e-4f);
        Assert.AreEqual(src.R, results[BlendMode.Src].R, 1e-3f);
        Assert.AreEqual(dst.G, results[BlendMode.Dst].G, 1e-3f);
        Assert.IsTrue(results[BlendMode.SrcOver].R > dst.R, "SrcOver 應偏向較高紅色之 src。");
        Assert.IsTrue(results[BlendMode.Multiply].R < src.R && results[BlendMode.Multiply].R < dst.R + 0.05f);
        Assert.IsTrue(results[BlendMode.Screen].B > src.B && results[BlendMode.Screen].B > dst.B);
    }

    /// <summary>驗證自訂 NSubstitute IBlender 可在光柵化期間透過 Paint.Blender 被調用並混合顏色。</summary>
    [TestMethod]
    public void Given_MockedIBlender_When_RasterizingPathWithCustomBlender_Then_InvokesCustomBlend()
    {
        // Arrange
        IBlender blender = Substitute.For<IBlender>();
        blender.Blend(Arg.Any<ColorF>(), Arg.Any<ColorF>()).Returns(new ColorF(0.1f, 0.9f, 0.2f, 1.0f));
        using GraphicsSurface surface = GraphicsSurface.CreateSoftware(16, 16);
        var path = new VectorPath();
        path.AddRect(new RectF(2f, 2f, 12f, 12f));
        var paint = new Paint { Color = Color.White, Blender = blender, Antialias = false };

        // Act
        using (FrameCanvas c = surface.BeginFrame())
        {
            c.DrawPath(path, paint);
        }
        byte[] buf = new byte[16 * 16 * 4];
        surface.TryCopyRgba(buf);

        // Assert
        blender.Received().Blend(Arg.Any<ColorF>(), Arg.Any<ColorF>());
        Assert.IsTrue(buf[((8 * 16) + 8) * 4 + 1] > 200);
    }

    /// <summary>驗證 SkSL 子集 RuntimeShader 解析數學函數與 uniform 並逐像素評估。</summary>
    [TestMethod]
    public void Given_SkslGradientShaderCode_When_SamplingCoordinates_Then_ReturnsExpectedColors()
    {
        // Arrange
        const string sksl = """
            uniform float2 u_res;
            half4 main(float2 coord) {
                float u = clamp(coord.x / u_res.x, 0.0, 1.0);
                float v = sin(u * 3.14159);
                return half4(u, v, 0.5, 1.0);
            }
            """;
        var shader = RuntimeShader.CompileSksl(sksl);
        shader.SetUniform("u_res", 100f, 100f);

        // Act
        ColorF c0 = shader.Sample(0f, 0f);
        ColorF cMid = shader.Sample(50f, 0f);

        // Assert
        Assert.IsTrue(c0.R < 0.05f);
        Assert.IsTrue(cMid.G > 0.7f);
    }

    /// <summary>驗證線性、徑向、角度掃描與雙圓錐漸層搭配不同 TileMode 都能取樣出有效像素。</summary>
    [DataTestMethod]
    [DataRow(TileMode.Clamp)]
    [DataRow(TileMode.Repeat)]
    [DataRow(TileMode.Mirror)]
    [DataRow(TileMode.Decal)]
    public void Given_GradientShadersWithTileModes_When_SampledOutOfRange_Then_RespectsTileMode(TileMode tile)
    {
        // Arrange
        GradientStop[] stops = [new(0f, Color.Rgb(255, 0, 0)), new(1f, Color.Rgb(0, 0, 255))];
        var lg = new LinearGradientShader(new PointF(0f, 0f), new PointF(10f, 0f), stops, tile);
        var rg = new RadialGradientShader(new PointF(0f, 0f), 10f, stops, tile);
        var sg = new SweepGradientShader(new PointF(0f, 0f), stops, 0f, 180f, tile);
        var cg = new TwoPointConicalGradientShader(new PointF(0f, 0f), 2f, new PointF(10f, 0f), 12f, stops, tile);

        // Act
        ColorF p1 = lg.Sample(15f, 0f);
        ColorF p2 = rg.Sample(15f, 0f);
        ColorF p3 = sg.Sample(0f, -10f);
        ColorF p4 = cg.Sample(8f, 0f);

        // Assert
        if (tile == TileMode.Decal)
        {
            Assert.AreEqual(0f, p1.A, 1e-3f);
            Assert.AreEqual(0f, p2.A, 1e-3f);
            Assert.AreEqual(0f, p3.A, 1e-3f);
        }
        else if (tile == TileMode.Clamp)
        {
            Assert.AreEqual(1f, p1.A, 1e-3f);
            Assert.IsTrue(p1.B > 0.9f && p1.R < 0.1f, "Clamp 超出終點應維持藍色終點。");
            Assert.IsTrue(p2.B > 0.9f && p2.R < 0.1f, "Radial Clamp 超出半徑應維持藍色終點。");
        }
        else
        {
            Assert.AreEqual(1f, p1.A, 1e-3f);
            Assert.IsTrue(p1.R > 0.35f && p1.B > 0.35f, $"{tile} 於 t=1.5 應落於紅藍中段混色。");
            Assert.IsTrue(p2.R > 0.35f && p2.B > 0.35f, $"Radial {tile} 於 r=1.5 應落於紅藍中段混色。");
        }
        Assert.IsTrue(p4.A > 0.9f && (p4.R + p4.B) > 0.8f, "TwoPointConical 內點應取樣出非透明紅藍漸層色。");
    }

    /// <summary>驗證 ColorFilter、MaskFilter 與 ImageFilter 濾鏡管線可套用至像素與影像緩衝區。</summary>
    [TestMethod]
    public void Given_ColorAndImageFilters_When_AppliedToSampledBuffer_Then_TransformsPixelsPredictably()
    {
        // Arrange
        var matrixFilter = ColorFilter.CreateLumaColor();
        var maskFilter = MaskFilter.CreateBlur(BlurStyle.Normal, 2f);
        var blurFilter = ImageFilter.CreateBlur(2f, 2f);
        var dropShadow = ImageFilter.CreateDropShadow(2f, 2f, 1f, 1f, Color.Rgb(255, 0, 0));
        var compose = ImageFilter.CreateCompose(dropShadow, blurFilter);
        byte[] buf = new byte[16 * 16 * 4];
        for (int y = 4; y < 12; y++)
        {
            for (int x = 4; x < 12; x++)
            {
                int o = ((y * 16) + x) * 4;
                buf[o] = 255; buf[o + 1] = 255; buf[o + 2] = 255; buf[o + 3] = 255;
            }
        }
        var img = new RgbaImage(16, 16, buf, hasNonOpaqueAlpha: true);

        // Act
        ColorF luma = matrixFilter.Apply(ColorF.FromColor(Color.Rgb(255, 0, 0)));
        RgbaImage filtered = compose.Process(img);

        // Assert（LumaColorFilter 對標 Skia：RGB 置零、Alpha 輸出 BT.709 亮度 0.2126）
        Assert.AreEqual(0f, luma.R, 1e-5f);
        Assert.AreEqual(0f, luma.G, 1e-5f);
        Assert.AreEqual(0f, luma.B, 1e-5f);
        Assert.AreEqual(0.2126f, luma.A, 1e-3f);
        Assert.AreEqual(2f, maskFilter.Sigma, 1e-5f);
        Assert.AreEqual(16, filtered.Width);
        Assert.AreEqual(16, filtered.Height);
        // 右下偏移 (13,13) 原本為全透明，經模糊與紅色陰影合成後應出現非零 Alpha 與偏紅像素
        int shadowIdx = ((13 * 16) + 13) * 4;
        Assert.IsTrue(filtered.RgbaPixels[shadowIdx + 3] > 0, "DropShadow+Blur 應在原方塊右下方產生陰影 Alpha。");
        Assert.IsTrue(filtered.RgbaPixels[shadowIdx] > filtered.RgbaPixels[shadowIdx + 2], "紅色陰影區 R 通道應大於 B 通道。");
    }

    /// <summary>驗證 FrameCanvas 的 SaveLayer（含 BackdropFilter 與 ClipPath／ClipRoundRect）正確合成背景模糊與形狀。</summary>
    [TestMethod]
    public void Given_GraphicsSurface_When_UsingSaveLayerAndClipPath_Then_ProducesAntiAliasedOutput()
    {
        // Arrange
        using GraphicsSurface surface = GraphicsSurface.CreateSoftware(64, 64);
        using GraphicsSurface surfaceNoBackdrop = GraphicsSurface.CreateSoftware(64, 64);

        // Act
        using (FrameCanvas c = surface.BeginFrame())
        {
            c.Clear(Color.Rgb(20, 40, 80));
            c.FillRect(new RectF(8f, 8f, 48f, 48f), Color.Rgb(255, 80, 40));
            using (c.ClipRoundRect(new RoundRect(new RectF(12f, 12f, 40f, 40f), 10f)))
            using (c.SaveLayer(paint: new LayerPaint { Opacity = 0.85f, BackdropFilter = ImageFilter.CreateBlur(3f, 3f) }))
            {
                c.DrawOval(new RectF(16f, 16f, 32f, 32f), new Paint { Color = Color.White, Antialias = true });
            }
        }
        using (FrameCanvas c = surfaceNoBackdrop.BeginFrame())
        {
            c.Clear(Color.Rgb(20, 40, 80));
            c.FillRect(new RectF(8f, 8f, 48f, 48f), Color.Rgb(255, 80, 40));
            using (c.ClipRoundRect(new RoundRect(new RectF(12f, 12f, 40f, 40f), 10f)))
            using (c.SaveLayer(paint: new LayerPaint { Opacity = 0.85f }))
            {
                c.DrawOval(new RectF(16f, 16f, 32f, 32f), new Paint { Color = Color.White, Antialias = true });
            }
        }
        byte[] rgba = new byte[64 * 64 * 4];
        byte[] rgbaNoBackdrop = new byte[64 * 64 * 4];
        bool ok = surface.TryCopyRgba(rgba) && surfaceNoBackdrop.TryCopyRgba(rgbaNoBackdrop);

        // Assert
        Assert.IsTrue(ok);
        int center = ((32 * 64) + 32) * 4;
        int outsideClip = ((9 * 64) + 9) * 4;
        int outerBg = ((2 * 64) + 2) * 4;
        Assert.IsTrue(rgba[center] > 235 && rgba[center + 1] > 210 && rgba[center + 2] > 200,
            $"中心白色橢圓未正確繪製：({rgba[center]}, {rgba[center + 1]}, {rgba[center + 2]}, {rgba[center + 3]})");
        Assert.AreEqual((byte)255, rgba[outsideClip]);
        Assert.AreEqual((byte)80, rgba[outsideClip + 1]);
        Assert.AreEqual((byte)20, rgba[outerBg]);
        Assert.AreEqual((byte)80, rgba[outerBg + 2]);
        Assert.IsFalse(rgba.AsSpan().SequenceEqual(rgbaNoBackdrop),
            "SaveLayer BackdropFilter 應實際對背景產生模糊差異，不可與無 BackdropFilter 相同。");
    }

    /// <summary>驗證 FrameCanvas 進階圖元（DrawVertices、DrawPatch、DrawAtlas、DrawImageNine）在純軟體管線正常渲染。</summary>
    [TestMethod]
    public void Given_AdvancedPrimitives_When_DrawnOnFrameCanvas_Then_PopulatesNonZeroPixels()
    {
        // Arrange
        using GraphicsSurface surface = GraphicsSurface.CreateSoftware(96, 96);
        var atlasImg = new RgbaImage(16, 16, Enumerable.Repeat((byte)255, 16 * 16 * 4).ToArray());
        PointF[] verts = [new(10f, 10f), new(50f, 10f), new(30f, 50f)];
        Color[] vColors = [Color.Rgb(255, 0, 0), Color.Rgb(0, 255, 0), Color.Rgb(0, 0, 255)];
        PointF[] cubics12 =
        [
            new(50f, 50f), new(60f, 45f), new(80f, 45f), new(90f, 50f),
            new(92f, 65f), new(92f, 80f), new(90f, 90f),
            new(80f, 92f), new(60f, 92f), new(50f, 90f),
            new(48f, 80f), new(48f, 65f)
        ];

        // Act
        Color[] patchColors = [Color.Rgb(255, 255, 0), Color.Rgb(0, 255, 255), Color.Rgb(255, 0, 255), Color.White];
        AtlasSprite[] sprites = [new AtlasSprite(new RectF(0f, 0f, 8f, 8f), Transform2D.CreateTranslation(2f, 70f), Color.Rgb(255, 0, 0))];
        using (FrameCanvas c = surface.BeginFrame())
        {
            c.Clear(Color.Black);
            c.DrawVertices(VertexMode.Triangles, verts, vColors, [], [], new Paint { Antialias = true });
            c.DrawPatch(cubics12, patchColors, [], new Paint());
            c.DrawAtlas(atlasImg, sprites);
            c.DrawImageNine(atlasImg, new RectI(4, 4, 8, 8), new RectF(60f, 10f, 24f, 24f));
        }
        byte[] rgba = new byte[96 * 96 * 4];
        surface.TryCopyRgba(rgba);

        // Assert（分別檢核四種進階圖元區域之非黑 RGB 像素，避免被 Clear(Black) 的 Alpha=255 誤導）
        Assert.IsTrue(HasBrightRgbInRect(rgba, 96, 20, 14, 20, 22), "DrawVertices 三角形區域未渲染出非黑像素。");
        Assert.IsTrue(HasBrightRgbInRect(rgba, 96, 56, 56, 28, 28), "DrawPatch Coons 曲面區域未渲染出非黑像素。");
        Assert.IsTrue(HasBrightRgbInRect(rgba, 96, 2, 70, 8, 8), "DrawAtlas 精靈區域未渲染出非黑像素。");
        Assert.IsTrue(HasBrightRgbInRect(rgba, 96, 62, 12, 20, 20), "DrawImageNine 九宮格貼圖區域未渲染出非黑像素。");
    }

    private static bool HasBrightRgbInRect(byte[] rgba, int width, int x0, int y0, int w, int h)
    {
        for (int y = y0; y < y0 + h; y++)
        {
            for (int x = x0; x < x0 + w; x++)
            {
                int o = ((y * width) + x) * 4;
                if (rgba[o] > 20 || rgba[o + 1] > 20 || rgba[o + 2] > 20)
                    return true;
            }
        }
        return false;
    }
}
