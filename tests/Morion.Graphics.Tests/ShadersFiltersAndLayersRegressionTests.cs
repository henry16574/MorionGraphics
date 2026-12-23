using System.Buffers.Binary;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Effects;
using Morion.Graphics.Filters;
using Morion.Graphics.Imaging;
using Morion.Graphics.Layers;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Tests;

/// <summary>驗證著色器、轉譯器、濾鏡、影像特效與多圖層系統之迴歸修復測試。</summary>
[TestClass]
public sealed class ShadersFiltersAndLayersRegressionTests
{
    /// <summary>驗證 SkslCrossCompiler 轉譯 Vulkan 時不翻轉 Y 軸、HLSL 使用 mul/atan2/float2、MSL 傳遞 _ubuf 給輔助函式。</summary>
    [TestMethod]
    public void Given_SkslWithVecMatAtanAndHelper_When_TranspiledToTargets_Then_EmitsCorrectPlatformCode()
    {
        // Arrange
        const string sksl = """
            uniform float2 scale;
            float helper(vec2 p) { return p.x * scale.x; }
            half4 main(float2 coord) {
                mat2 m = mat2(1.0, 0.0, 0.0, 1.0);
                vec2 v = m * coord;
                float a = atan(v.y, v.x);
                return half4(helper(v), a, 0.0, 1.0);
            }
            """;
        RuntimeShader shader = RuntimeShader.CompileSksl(sksl);

        // Act
        bool vkOk = SkslCrossCompiler.TryTranspile(shader, SkslTargetLanguage.GlslVulkan450, out string vk, out _, out _);
        bool hlslOk = SkslCrossCompiler.TryTranspile(shader, SkslTargetLanguage.Hlsl, out string hlsl, out _, out _);
        bool mslOk = SkslCrossCompiler.TryTranspile(shader, SkslTargetLanguage.Msl, out string msl, out _, out _);

        // Assert
        Assert.IsTrue(vkOk && hlslOk && mslOk);
        Assert.IsTrue(vk.Contains("gl_FragCoord.xy + _morion_rect.xy", StringComparison.Ordinal));
        Assert.IsFalse(vk.Contains("_morion_rect.w - gl_FragCoord.y", StringComparison.Ordinal));
        Assert.IsTrue(hlsl.Contains("mul(coord, m)", StringComparison.Ordinal));
        Assert.IsTrue(hlsl.Contains("atan2(", StringComparison.Ordinal));
        Assert.IsFalse(hlsl.Contains("vec2", StringComparison.Ordinal));
        Assert.IsTrue(msl.Contains("helper(float2 p, constant MorionUniforms& _ubuf)", StringComparison.Ordinal));
        Assert.IsTrue(msl.Contains("helper(v, _ubuf)", StringComparison.Ordinal));
    }

    /// <summary>驗證 SkSL 統一變數置換不會污染結構體欄位名稱。</summary>
    [TestMethod]
    public void Given_SkslUniformSharingNameWithStructField_When_Transpiled_Then_PreservesMemberAccess()
    {
        // Arrange
        const string sksl = """
            uniform float gain;
            struct S { float gain; };
            half4 main(float2 coord) {
                S s = S(0.5);
                return half4(s.gain * gain, 0.0, 0.0, 1.0);
            }
            """;
        RuntimeShader shader = RuntimeShader.CompileSksl(sksl);

        // Act
        bool ok = SkslCrossCompiler.TryTranspile(shader, SkslTargetLanguage.Hlsl, out string hlsl, out _, out _);

        // Assert
        Assert.IsTrue(ok);
        Assert.IsTrue(hlsl.Contains("s.gain * (_u_gain.x)", StringComparison.Ordinal));
    }

    /// <summary>驗證 RuntimeShader 在反轉 smoothstep(0.8, 0.2, 0.5) 與 SIMD 寬度 >= 16 時結果精準一致。</summary>
    [TestMethod]
    public void Given_InvertedSmoothStepSksl_When_RenderedWideImage_Then_MatchesExpectedValue()
    {
        // Arrange
        const string sksl = """
            half4 main(float2 coord) {
                float v = smoothstep(0.8, 0.2, 0.5);
                return half4(v, v, v, 1.0);
            }
            """;
        RuntimeShader shader = RuntimeShader.CompileSksl(sksl);

        // Act
        RgbaImage img = shader.RenderToImage(32, 4);

        // Assert
        Assert.IsTrue(Math.Abs(img.RgbaPixels[0] - 128) <= 2, $"Expected ~128, got {img.RgbaPixels[0]}");
        Assert.IsTrue(Math.Abs(img.RgbaPixels[(20 * 4)] - 128) <= 2, $"Expected ~128 at SIMD lane 20, got {img.RgbaPixels[20 * 4]}");
    }

    /// <summary>驗證 RuntimeShader 之向量等式比較涵蓋所有分量且 Bytecode/SIMD 路徑一致。</summary>
    [TestMethod]
    public void Given_Vec2EqualityDifferingInY_When_Evaluated_Then_ReturnsFalse()
    {
        // Arrange
        const string sksl = """
            half4 main(float2 coord) {
                float eq = (vec2(1.0, 2.0) == vec2(1.0, 3.0)) ? 1.0 : 0.0;
                return half4(eq, eq, eq, 1.0);
            }
            """;
        RuntimeShader shader = RuntimeShader.CompileSksl(sksl);

        // Act
        RgbaImage img = shader.RenderToImage(24, 2);

        // Assert
        Assert.AreEqual((byte)0, img.RgbaPixels[0]);
        Assert.AreEqual((byte)0, img.RgbaPixels[16 * 4]);
    }

    /// <summary>驗證 RuntimeShader 支援 mat2 乘法、vec2*mat2、單元負號 -mat2 與區塊註解/科學記號。</summary>
    [TestMethod]
    public void Given_MatrixMathAndBlockCommentSksl_When_Sampled_Then_ComputesAccurateValues()
    {
        // Arrange
        const string sksl = """
            /* matrix regression */
            half4 main(float2 coord) {
                mat2 a = mat2(2.0, 0.0, 0.0, 3.0);
                mat2 b = -a;
                mat2 c = a * b;
                vec2 v = vec2(1.0, 1.0) * c;
                float eps = 1e-3;
                return half4(clamp(-v.x * 0.1 + eps, 0.0, 1.0), clamp(-v.y * 0.1, 0.0, 1.0), 0.0, 1.0);
            }
            """;
        RuntimeShader shader = RuntimeShader.CompileSksl(sksl);

        // Act
        ColorF sample = shader.Sample(0f, 0f);

        // Assert
        Assert.AreEqual(0.401f, sample.R, 0.005f);
        Assert.AreEqual(0.9f, sample.G, 0.005f);
    }

    /// <summary>驗證 uniform float2 之宣告維度於 length(u) 中正確保留。</summary>
    [TestMethod]
    public void Given_DeclaredFloat2Uniform_When_LengthCalled_Then_IgnoresUnusedZWComponents()
    {
        // Arrange
        const string sksl = """
            uniform float2 dir;
            half4 main(float2 coord) {
                float len = length(dir);
                return half4(len * 0.1, 0.0, 0.0, 1.0);
            }
            """;
        RuntimeShader shader = RuntimeShader.CompileSksl(sksl).SetUniform("dir", 3f, 4f, 100f, 100f);

        // Act
        RgbaImage img = shader.RenderToImage(16, 2);

        // Assert
        Assert.IsTrue(Math.Abs(img.RgbaPixels[0] - 128) <= 2, $"Expected ~128 (len=5*0.1), got {img.RgbaPixels[0]}");
    }

    /// <summary>驗證 SkSL 內建函式參數數量錯誤時於編譯期拒絕並回傳 false。</summary>
    [TestMethod]
    public void Given_InvalidBuiltinArgCount_When_TryCompileSkslCalled_Then_ReturnsFalseWithError()
    {
        // Arrange
        const string badSksl = "half4 main(float2 coord) { return half4(sin(), 0.0, 0.0, 1.0); }";

        // Act
        bool ok = RuntimeShader.TryCompileSksl(badSksl, out RuntimeShader? shader, out string? error);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(shader);
        Assert.IsFalse(string.IsNullOrEmpty(error));
    }

    /// <summary>驗證未排序之漸層色標會先複製排序而不污染呼叫端陣列，且極端座標 SweepGradient 不會無窮迴圈。</summary>
    [TestMethod]
    public void Given_UnsortedStopsAndExtremeSweepCoord_When_Sampled_Then_SortsSafelyWithoutMutatingInput()
    {
        // Arrange
        GradientStop[] stops = [new(1f, Color.Rgb(0, 0, 255)), new(0f, Color.Rgb(255, 0, 0))];
        var linear = new LinearGradientShader(new PointF(0f, 0f), new PointF(10f, 0f), stops);
        var sweep = new SweepGradientShader(new PointF(0f, 0f), stops);

        // Act
        ColorF left = linear.Sample(0f, 0f);
        ColorF extreme = sweep.Sample(1e30f, -1e30f);

        // Assert
        Assert.AreEqual(1f, stops[0].Offset, 1e-6f);
        Assert.AreEqual(1f, left.R, 0.02f);
        Assert.IsTrue(float.IsFinite(extreme.R) && float.IsFinite(extreme.A));
    }

    /// <summary>驗證 ColorFilter 拒絕非 0/256 之 LUT 長度，且 InvertLightness 保留色相並反轉明度。</summary>
    [TestMethod]
    public void Given_InvalidTableLength_When_CreateTableCalled_Then_ThrowsArgumentException()
    {
        // Arrange
        byte[] badLut = new byte[128];

        // Act
        Action act = () => ColorFilter.CreateTable(badLut);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>驗證 ColorFilter.CreateHighContrast(InvertLightness) 反轉 HSL 明度。</summary>
    [TestMethod]
    public void Given_DarkRedColor_When_InvertLightnessApplied_Then_ProducesLightRed()
    {
        // Arrange
        ColorFilter cf = ColorFilter.CreateHighContrast(grayscale: false, invertStyle: HighContrastInvertStyle.InvertLightness, contrast: 0f);

        // Act
        ColorF res = cf.Apply(new ColorF(0.4f, 0f, 0f, 1f));

        // Assert
        Assert.IsTrue(res.R > 0.9f && res.G > 0.5f && res.B > 0.5f && res.R > res.G);
    }

    /// <summary>驗證 ImageFilter.CreateCompose 串接含 input 子圖之 ColorFilterImageFilter 時不會遺失 input 子圖。</summary>
    [TestMethod]
    public void Given_ComposeWithColorFilterHavingInputSubgraph_When_TryProcessIntoCalled_Then_AppliesInputSubgraph()
    {
        // Arrange
        byte[] px = new byte[16 * 16 * 4];
        px[(((8 * 16) + 8) * 4) + 0] = 255;
        px[(((8 * 16) + 8) * 4) + 3] = 255;
        var src = new RgbaImage(16, 16, px, hasNonOpaqueAlpha: true);
        ColorFilter identity = ColorFilter.CreateColorMatrix([1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0]);
        ImageFilter outer = ImageFilter.CreateColorFilter(identity, ImageFilter.CreateOffset(2f, 0f));
        ImageFilter composed = ImageFilter.CreateCompose(outer, ImageFilter.CreateColorFilter(identity));
        byte[] dst = new byte[px.Length];

        // Act
        bool ok = composed.TryProcessInto(src, dst, out _);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual((byte)255, dst[(((8 * 16) + 10) * 4) + 0]);
        Assert.AreEqual((byte)0, dst[(((8 * 16) + 8) * 4) + 3]);
    }

    /// <summary>驗證 ImageEffectOptions 保留明確設定之 GradientOpacity = 0，並拒絕溢位之 ShadowOffsetX。</summary>
    [TestMethod]
    public void Given_ExplicitZeroGradientOpacityAndExtremeShadowOffset_When_ValidatedAndResolved_Then_HonorsRules()
    {
        // Arrange
        var explicitZero = new ImageEffectOptions { GradientOverlayStyle = ImageGradientOverlayStyle.Linear, GradientOpacity = 0.0 };
        var badOffset = new ImageEffectOptions { DropShadow = true, ShadowOffsetX = int.MinValue };

        // Act
        ImageEffectOptions resolved = explicitZero.ResolveEffective();
        bool badValid = badOffset.IsValid(out string? err);

        // Assert
        Assert.AreEqual(0.0, resolved.GradientOpacity, 1e-9);
        Assert.IsFalse(badValid);
        Assert.IsFalse(string.IsNullOrEmpty(err));
    }

    /// <summary>驗證 LayerCompositor 局部髒矩形不會清除範圍外像素，且 PassThrough 群組支援 Transform/BlendMode/Effects。</summary>
    [TestMethod]
    public void Given_DirtyRectAndPassThroughGroupWithTransform_When_Composited_Then_PreservesOutsideAndTransformsGroup()
    {
        // Arrange
        var doc = new LayeredDocument(16, 16, Color.Transparent);
        GroupLayer grp = doc.AddGroupLayer("G", GroupBlendMode.PassThrough);
        grp.Transform = Transform2D.CreateTranslation(4f, 0f);
        RasterLayer r = doc.AddRasterLayer("R", parent: grp);
        r.SetPixel(2, 2, Color.Rgb(255, 0, 0));

        byte[] dst = new byte[16 * 16 * 4];
        dst[0] = 77;
        dst[3] = 255;

        // Act
        doc.CompositeInto(dst, out _, new RectI(4, 0, 12, 8));

        // Assert
        Assert.AreEqual((byte)77, dst[0]);
        Assert.AreEqual((byte)255, dst[(((2 * 16) + 6) * 4) + 0]);
        Assert.AreEqual((byte)0, dst[(((2 * 16) + 2) * 4) + 3]);
    }

    /// <summary>驗證 DocumentSnapshotCommand Undo/Redo 保留 LayerNode.Id 與選區，且 DuplicateLayer 產生新 Id。</summary>
    [TestMethod]
    public void Given_DocumentSnapshotCommand_When_UndoAndRedoCalled_Then_PreservesIdsAndSelection()
    {
        // Arrange
        var doc = new LayeredDocument(16, 16);
        RasterLayer layer = doc.AddRasterLayer("Orig");
        Guid origId = layer.Id;
        doc.Selection = SelectionMask.FromRect(16, 16, new RectI(2, 2, 4, 4));
        DocumentSnapshotCommand cmd = DocumentSnapshotCommand.Capture(doc, "Dup", d => d.DuplicateLayer(layer));
        Guid dupId = doc.Layers[1].Id;

        // Act
        cmd.Undo();
        bool foundAfterUndo = doc.FindLayer(origId) is not null;
        bool selAfterUndo = doc.Selection is not null;
        cmd.Execute();

        // Assert
        Assert.AreNotEqual(origId, dupId);
        Assert.IsTrue(foundAfterUndo);
        Assert.IsTrue(selAfterUndo);
        Assert.IsNotNull(doc.FindLayer(origId));
        Assert.IsNotNull(doc.FindLayer(dupId));
    }

    /// <summary>驗證 RasterizeLayer 於隱藏圖層會保留像素內容與 Visible=false，且 CropCanvas 遇到鎖定圖層會原子拒絕。</summary>
    [TestMethod]
    public void Given_HiddenVectorLayerAndLockedLayer_When_RasterizeAndCropCalled_Then_PreservesContentAndRejectsCropAtomically()
    {
        // Arrange
        var doc = new LayeredDocument(16, 16);
        VectorLayer vec = doc.AddVectorLayer("HiddenVec", c => c.FillRect(new RectF(2, 2, 6, 6), Color.Rgb(0, 200, 0)));
        vec.Visible = false;
        RasterLayer r1 = doc.AddRasterLayer("Unlocked");
        r1.SetPixel(1, 1, Color.Rgb(255, 0, 0));
        doc.AddRasterLayer("Locked").Locked = true;

        // Act
        RasterLayer rasterized = doc.RasterizeLayer(vec);
        Action cropAct = () => doc.CropCanvas(new RectI(2, 2, 8, 8));

        // Assert
        Assert.IsFalse(rasterized.Visible);
        Assert.AreEqual((byte)200, rasterized.GetPixel(4, 4).G);
        Assert.ThrowsException<InvalidOperationException>(cropAct);
        Assert.AreEqual(16, doc.Width);
        Assert.AreEqual(16, r1.Width);
    }

    /// <summary>驗證 LayeredDocumentSerializer 會 Round-trip Selection，且遇到毀損向量遮罩點數不符時拋出 InvalidDataException。</summary>
    [TestMethod]
    public void Given_DocumentWithSelection_When_SavedAndLoaded_Then_PreservesSelection()
    {
        // Arrange
        var doc = new LayeredDocument(12, 12, Color.Black);
        doc.Selection = SelectionMask.FromRect(12, 12, new RectI(3, 3, 4, 4));
        using var ms = new MemoryStream();

        // Act
        doc.Save(ms);
        ms.Position = 0;
        LayeredDocument loaded = LayeredDocument.Load(ms);

        // Assert
        Assert.IsNotNull(loaded.Selection);
        Assert.AreEqual((byte)255, loaded.Selection!.Coverage[(4 * 12) + 4]);
        Assert.AreEqual((byte)0, loaded.Selection.Coverage[0]);
    }

    /// <summary>驗證 LayeredDocumentSerializer 拒絕長度 mismatch 之惡意向量遮罩並拋出 InvalidDataException。</summary>
    [TestMethod]
    public void Given_CorruptVectorMaskPointCount_When_LoadCalled_Then_ThrowsInvalidDataException()
    {
        // Arrange
        using var payloadMs = new MemoryStream();
        using (var w = new BinaryWriter(payloadMs, Encoding.UTF8, leaveOpen: true))
        {
            w.Write(8); w.Write(8);
            w.Write((byte)0); w.Write((byte)0); w.Write((byte)0); w.Write((byte)0);
            w.Write(1); // 1 layer
            w.Write((byte)LayerKind.Fill);
            w.Write(Guid.NewGuid().ToByteArray());
            w.Write("BadMask");
            w.Write(true); w.Write(false); w.Write(1f); w.Write(1f);
            w.Write((byte)BlendMode.SrcOver); w.Write(false);
            w.Write(1f); w.Write(0f); w.Write(0f); w.Write(1f); w.Write(0f); w.Write(0f);
            w.Write(true); // has mask
            w.Write((byte)LayerMaskMode.Alpha); w.Write(false); w.Write(true); w.Write(0f); w.Write(1f); w.Write(0); w.Write(0);
            w.Write(0); // no raster png
            w.Write(true); // has vector mask
            w.Write((byte)PathFillType.Winding);
            w.Write(1); w.Write((byte)PathVerb.MoveTo); // expects 1 point
            w.Write(0); // 0 points -> corrupt!
            w.Write(0); // 0 weights
            w.Write(false); // no effects
            w.Write((byte)0); // no color filter
            w.Write((byte)0); w.Write((byte)0); w.Write((byte)0); w.Write((byte)255);
            w.Write(false); // no gradient
            w.Write(false); // no selection
        }
        byte[] payload = payloadMs.ToArray();
        byte[] file = new byte[16 + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(0, 4), LayeredDocumentSerializer.FormatMagic);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(4, 4), LayeredDocumentSerializer.FormatVersion);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(8, 4), payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(12, 4), ComputeCrc32(payload));
        Buffer.BlockCopy(payload, 0, file, 16, payload.Length);
        using var ms = new MemoryStream(file);

        // Act
        Action act = () => _ = LayeredDocument.Load(ms);

        // Assert
        Assert.ThrowsException<InvalidDataException>(act);
    }

    /// <summary>驗證 DrawBrushStroke 之 Opacity 作為單筆最大透明度上限，不因重疊筆刷印記疊加至 255，且 FillSelection 遵循 layer.Offset。</summary>
    [TestMethod]
    public void Given_OverlappingBrushDabsWithHalfOpacity_When_Drawn_Then_CapsAlphaAtHalf()
    {
        // Arrange
        var layer = new RasterLayer(24, 24, "BrushCap");
        BrushPoint[] pts = [new(12f, 12f), new(12.2f, 12f), new(12.4f, 12f), new(12.6f, 12f), new(12.8f, 12f), new(13f, 12f)];
        var brush = new BrushSettings(Color.Rgb(255, 0, 0), Radius: 4f, Hardness: 1f, Opacity: 0.5f, Flow: 1f, Spacing: 0.05f);

        // Act
        RasterLayerEditor.DrawBrushStroke(layer, pts, brush);

        // Assert
        byte alpha = layer.GetPixel(12, 12).A;
        Assert.IsTrue(alpha is >= 125 and <= 130, $"Expected stroke alpha capped near 128, got {alpha}");
    }

    /// <summary>驗證 RasterLayerEditor.FillSelection 會依據 layer.Offset 正確對應文件選區座標。</summary>
    [TestMethod]
    public void Given_OffsetRasterLayer_When_FillSelectionCalled_Then_SamplesSelectionInDocumentCoords()
    {
        // Arrange
        var layer = new RasterLayer(8, 8, "OffsetLayer") { Offset = new PointI(4, 0) };
        var sel = SelectionMask.FromRect(16, 16, new RectI(6, 0, 4, 8));

        // Act
        RasterLayerEditor.FillSelection(layer, Color.Rgb(0, 255, 0), sel);

        // Assert
        Assert.AreEqual((byte)0, layer.GetPixel(0, 2).A);
        Assert.AreEqual((byte)255, layer.GetPixel(2, 2).G);
    }

    /// <summary>驗證 RasterPatchCommand 於圖層縮小後 Undo/Redo 不會拋出緩衝區越界例外。</summary>
    [TestMethod]
    public void Given_ShrunkLayer_When_RasterPatchCommandUndone_Then_ClampsSafelyWithoutThrowing()
    {
        // Arrange
        var doc = new LayeredDocument(16, 16);
        RasterLayer layer = doc.AddRasterLayer("Shrink");
        RasterPatchCommand cmd = RasterPatchCommand.Capture(doc, layer, new RectI(4, 4, 8, 8), "Paint", l => l.SetPixel(6, 6, Color.Rgb(255, 0, 0)));
        RasterLayerEditor.Crop(layer, new RectI(0, 0, 6, 6));

        // Act
        cmd.Undo();
        cmd.Execute();

        // Assert
        Assert.AreEqual(6, layer.Width);
        Assert.AreEqual(6, layer.Height);
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < data.Length; i++)
        {
            crc ^= data[i];
            for (int k = 0; k < 8; k++)
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : (crc >> 1);
        }
        return crc ^ 0xFFFFFFFFu;
    }
}
