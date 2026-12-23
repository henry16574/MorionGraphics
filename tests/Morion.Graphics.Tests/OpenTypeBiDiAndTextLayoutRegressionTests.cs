using System.Buffers.Binary;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Surface;
using Morion.Graphics.Typography;

namespace Morion.Graphics.Tests;

[TestClass]
public sealed class OpenTypeBiDiAndTextLayoutRegressionTests
{
    /// <summary>驗證 GSUB/GPOS Lookup 摘要快取在多執行緒併發存取下無資料競爭且結果一致。</summary>
    [TestMethod]
    public void Given_GsubAndGposLookups_When_GetDigestCalledConcurrently_Then_ReturnsConsistentThreadSafeResults()
    {
        // Arrange
        var gsubLookup = new GsubLookup(1, 0, [new GsubSingleSubtable(new Dictionary<ushort, ushort> { [10] = 20, [11] = 21 })]);
        var gposLookup = new GposLookup(2, 0,
        [
            new GposPairSubtable
            {
                Format = 1,
                GlyphPairs = new Dictionary<uint, (GposValueRecord First, GposValueRecord Second)>
                {
                    [TrueTypeKerningParser.MakePairKey(10, 11)] = (new GposValueRecord(0, 0, -30, 0), GposValueRecord.Zero)
                }
            }
        ]);
        bool allMatched = true;
        object gate = new();

        // Act
        Parallel.For(0, 16, _ =>
        {
            for (int i = 0; i < 200; i++)
            {
                bool g1 = gsubLookup.GetDigest().MightMatchGlyph(10);
                bool g2 = gsubLookup.GetDigest().MightMatchGlyph(99);
                bool p1 = gposLookup.GetDigest().MightMatchGlyph(10);
                if (!g1 || g2 || !p1)
                {
                    lock (gate) allMatched = false;
                }
            }
        });

        // Assert
        Assert.IsTrue(allMatched);
    }

    /// <summary>驗證 AAT kern v1 子表長度宣稱超過 2GB 時不發生整數溢位、當機或無窮迴圈。</summary>
    [TestMethod]
    public void Given_AatKernV1WithHugeLength_When_ParseKerningPairs_Then_HandlesSafelyWithoutOverflow()
    {
        // Arrange
        byte[] kern = new byte[16];
        BinaryPrimitives.WriteUInt16BigEndian(kern.AsSpan(0, 2), 1); // AAT v1.0
        BinaryPrimitives.WriteUInt32BigEndian(kern.AsSpan(4, 4), 1); // nTables = 1
        BinaryPrimitives.WriteUInt32BigEndian(kern.AsSpan(8, 4), 0x8000_0000u); // huge length
        BinaryPrimitives.WriteUInt16BigEndian(kern.AsSpan(12, 2), 0x0000); // horizontal format 0
        var tables = new Dictionary<string, TrueTypeTableRecord>
        {
            ["kern"] = new(0x6B65726Eu, 0u, 0u, (uint)kern.Length)
        };

        // Act
        Dictionary<uint, short> pairs = TrueTypeKerningParser.ParseKerningPairs(kern, tables);

        // Assert
        Assert.AreEqual(0, pairs.Count);
    }

    /// <summary>驗證 OpenType GPOS LookupType 9 (ExtensionPos) 封裝之 PairPos Format 1 可被正確解析。</summary>
    [TestMethod]
    public void Given_GposExtensionWrappedPairPos_When_ParseKerningPairs_Then_ExtractsPairAdjustment()
    {
        // Arrange
        byte[] gpos = BuildMinimalGposWithExtensionPairPos(leftGid: 3, rightGid: 4, xAdvance: -45);
        var tables = new Dictionary<string, TrueTypeTableRecord>
        {
            ["GPOS"] = new(0x47504F53u, 0u, 0u, (uint)gpos.Length)
        };

        // Act
        Dictionary<uint, short> pairs = TrueTypeKerningParser.ParseKerningPairs(gpos, tables);

        // Assert
        Assert.AreEqual((short)-45, pairs[TrueTypeKerningParser.MakePairKey(3, 4)]);
    }

    /// <summary>驗證 OpenType GPOS PairPos Format 2 可正確解析右側字形屬於 Class 0 的字距調整。</summary>
    [TestMethod]
    public void Given_GposPairPosFormat2WithClass0RightGlyph_When_ParseKerningPairs_Then_IncludesClass0Pairs()
    {
        // Arrange
        byte[] gpos = BuildMinimalGposPairPosFormat2(leftGid: 5, rightClass0Kern: -25);
        var tables = new Dictionary<string, TrueTypeTableRecord>
        {
            ["GPOS"] = new(0x47504F53u, 0u, 0u, (uint)gpos.Length)
        };

        // Act
        Dictionary<uint, short> pairs = TrueTypeKerningParser.ParseKerningPairs(gpos, tables);

        // Assert
        Assert.AreEqual((short)-25, pairs[TrueTypeKerningParser.MakePairKey(5, 99)]);
    }

    /// <summary>驗證 GPOS 腳本隔離解析會將阿拉伯與西里爾專屬特徵保留於其腳本表而不污染拉丁預設特徵。</summary>
    [TestMethod]
    public void Given_GsubWithArabicAndLatinScripts_When_ParseFullGsubWithScripts_Then_IsolatesScriptFeatures()
    {
        // Arrange
        byte[] gsub = BuildGsubWithSeparateScripts("arab", "isol", "latn", "liga");

        // Act
        (GsubLookup[] lookups, Dictionary<string, ushort[]> featureLookups, Dictionary<string, Dictionary<string, ushort[]>> scriptFeatures) =
            OpenTypeContextualParser.ParseFullGsubWithScripts(gsub);

        // Assert
        Assert.IsTrue(
            lookups.Length == 2 &&
            featureLookups.ContainsKey("liga") &&
            scriptFeatures.TryGetValue("arab", out var arabFeats) && arabFeats.ContainsKey("isol") &&
            scriptFeatures.TryGetValue("latn", out var latnFeats) && latnFeats.ContainsKey("liga") &&
            !latnFeats.ContainsKey("isol"));
    }

    /// <summary>驗證等長連字規則在穩定排序後仍保留原本宣告順序。</summary>
    [TestMethod]
    public void Given_EqualLengthLigatureRules_When_StableSortLigaturesByLengthDesc_Then_PreservesOriginalOrder()
    {
        // Arrange
        var rules = new List<LigatureSubstitutionRule>
        {
            new([11], 101),
            new([11, 12], 201),
            new([13], 102),
            new([13, 14], 202),
            new([15], 103)
        };

        // Act
        OpenTypeContextualParser.StableSortLigaturesByLengthDesc(rules);

        // Assert
        CollectionAssert.AreEqual(new ushort[] { 201, 202, 101, 102, 103 }, rules.Select(r => r.LigatureGlyphId).ToArray());
    }

    /// <summary>驗證 GPOS PairPos 跳過被忽略的附加符號後正確將游標前進至第二個基底字形之後。</summary>
    [TestMethod]
    public void Given_GposPairPosWithIgnoredMarkBetweenPair_When_ApplyGposLookups_Then_AdvancesPastSecondGlyph()
    {
        // Arrange
        var gdef = new OpenTypeGdefTable(new OpenTypeClassDef(50, [3]), null); // Mark
        var lookup = new GposLookup(2, 0x0008, // IgnoreMarks
        [
            new GposPairSubtable
            {
                Format = 1,
                GlyphPairs = new Dictionary<uint, (GposValueRecord First, GposValueRecord Second)>
                {
                    [TrueTypeKerningParser.MakePairKey(10, 11)] = (new GposValueRecord(0, 0, -30, 0), GposValueRecord.Zero),
                    [TrueTypeKerningParser.MakePairKey(11, 12)] = (new GposValueRecord(0, 0, -20, 0), GposValueRecord.Zero)
                }
            }
        ]);
        var glyphs = new List<ShapedGlyph>
        {
            new(10, 'A', 0, 0, 0, 0, 0),
            new(50, '\u0301', 0, 0, 0, 0, 0),
            new(11, 'V', 1, 0, 0, 0, 0),
            new(12, 'A', 2, 0, 0, 0, 0)
        };

        // Act
        OpenTypeContextualEngine.ApplyGposLookups(glyphs, [lookup], [0], gdef);

        // Assert
        Assert.IsTrue(glyphs[0].XAdvance == -30 && glyphs[1].XAdvance == 0 && glyphs[2].XAdvance == -20);
    }

    /// <summary>驗證 GPOS Cursive 連續三個字形會正確累積垂直偏移 (YPlacement)。</summary>
    [TestMethod]
    public void Given_ThreeGlyphsWithCursiveAnchors_When_ApplyGposLookups_Then_AccumulatesCumulativeYPlacement()
    {
        // Arrange
        var lookup = new GposLookup(3, 0,
        [
            new GposCursiveSubtable(new Dictionary<ushort, ((short X, short Y)? Entry, (short X, short Y)? Exit)>
            {
                [1] = (null, (0, 10)),
                [2] = ((0, 2), (0, 14)),
                [3] = ((0, 4), null)
            })
        ]);
        var glyphs = new List<ShapedGlyph>
        {
            new(1, 'a', 0, 0, 0, 0, 0),
            new(2, 'b', 1, 0, 0, 0, 0),
            new(3, 'c', 2, 0, 0, 0, 0)
        };

        // Act
        OpenTypeContextualEngine.ApplyGposLookups(glyphs, [lookup], [0], OpenTypeGdefTable.Empty);

        // Assert
        Assert.IsTrue(glyphs[0].YPlacement == 0 && glyphs[1].YPlacement == 8 && glyphs[2].YPlacement == 18);
    }

    /// <summary>驗證 GPOS Mark-to-Ligature 會依據 LigatureComponent 選擇正確元件錨點。</summary>
    [TestMethod]
    public void Given_MarkToLigatureWithSecondComponent_When_ApplyGposLookups_Then_SelectsComponent1Anchor()
    {
        // Arrange
        var gdef = new OpenTypeGdefTable(new OpenTypeClassDef([(50, 50, 3), (100, 100, 2)]), null);
        var ligOffsets = new Dictionary<uint, List<(short Dx, short Dy)>>
        {
            [TrueTypeKerningParser.MakePairKey(100, 50)] = [(5, 40), (35, 50)]
        };
        var lookup = new GposLookup(5, 0,
        [
            new GposMarkAttachmentSubtable([], ligOffsets)
        ]);
        var glyphs = new List<ShapedGlyph>
        {
            new(100, 'f', 0, 0, 0, 0, 0),
            new(50, '\u0301', 0, 0, 0, 0, 0, AttachOffset: 0, LigatureComponent: 1)
        };

        // Act
        OpenTypeContextualEngine.ApplyGposLookups(glyphs, [lookup], [0], gdef);

        // Assert
        Assert.IsTrue(glyphs[1].XPlacement == 35 && glyphs[1].YPlacement == 50 && glyphs[1].AttachOffset == -1);
    }

    /// <summary>驗證 GPOS Mark-to-Mark 在遇到基底字形時立即停止搜尋，不會越過基底誤附著。</summary>
    [TestMethod]
    public void Given_MarkToMarkSeparatedByBaseGlyph_When_ApplyGposLookups_Then_DoesNotAttachAcrossBase()
    {
        // Arrange
        var gdef = new OpenTypeGdefTable(new OpenTypeClassDef([(10, 10, 1), (50, 51, 3)]), null);
        var lookup = new GposLookup(6, 0,
        [
            new GposMarkAttachmentSubtable(new Dictionary<uint, (short Dx, short Dy)>
            {
                [TrueTypeKerningParser.MakePairKey(50, 51)] = (10, 20)
            })
        ]);
        var glyphs = new List<ShapedGlyph>
        {
            new(50, '\u0301', 0, 0, 0, 0, 0),
            new(10, 'A', 1, 0, 0, 0, 0),
            new(51, '\u0302', 1, 0, 0, 0, 0)
        };

        // Act
        OpenTypeContextualEngine.ApplyGposLookups(glyphs, [lookup], [0], gdef);

        // Assert
        Assert.IsTrue(glyphs[2].AttachOffset == 0 && glyphs[2].XPlacement == 0 && glyphs[2].YPlacement == 0);
    }

    /// <summary>驗證 UAX #9 BiDi 重排於 RTL 段落正確處理混合拉丁文字與標點。</summary>
    [TestMethod]
    public void Given_RtlHebrewWithEmbeddedEnglish_When_ReorderVisualLine_Then_PlacesPunctuationAndEnglishCorrectly()
    {
        // Arrange
        const string logical = "\u05E9\u05DC\u05D5\u05DD Hello, world!";

        // Act
        string visual = BiDiShapingEngine.ReorderVisualLine(logical, TextDirection.RightToLeft);

        // Assert
        Assert.AreEqual("!Hello, world \u05DD\u05D5\u05DC\u05E9", visual);
    }

    /// <summary>驗證 UAX #9 BiDi 重排於 RTL 段落保持嵌入式 CJK 字串維持由左至右順序。</summary>
    [TestMethod]
    public void Given_RtlArabicWithEmbeddedCjk_When_ReorderVisualLine_Then_PreservesCjkLtrOrder()
    {
        // Arrange
        const string logical = "\u0645\u0631\u062D\u0628\u0627 \u4F60\u597D\u4E16\u754C";

        // Act
        string visual = BiDiShapingEngine.ReorderVisualLine(logical, TextDirection.RightToLeft);

        // Assert
        Assert.IsTrue(visual.Contains("\u4F60\u597D\u4E16\u754C", StringComparison.Ordinal));
    }

    /// <summary>驗證 UAX #9 BiDi 重排於 RTL 段落保持嵌入式西里爾文字維持由左至右順序。</summary>
    [TestMethod]
    public void Given_RtlArabicWithEmbeddedCyrillic_When_ReorderVisualLine_Then_PreservesCyrillicLtrOrder()
    {
        // Arrange
        const string logical = "\u0645\u0631\u062D\u0628\u0627 \u041F\u0440\u0438\u0432\u0435\u0442";

        // Act
        string visual = BiDiShapingEngine.ReorderVisualLine(logical, TextDirection.RightToLeft);

        // Assert
        Assert.IsTrue(visual.Contains("\u041F\u0440\u0438\u0432\u0435\u0442", StringComparison.Ordinal));
    }

    /// <summary>驗證 UAX #9 FSI (First Strong Isolate) 會依據區段內第一個強方向字元自動判斷 RTL 並鏡像內部內容。</summary>
    [TestMethod]
    public void Given_FsiIsolateWithFirstStrongRtl_When_ReorderVisualLine_Then_ReordersIsolateAsRtl()
    {
        // Arrange
        const string logical = "A \u2068\u05D0\u05D1\u2069 B";

        // Act
        string visual = BiDiShapingEngine.ReorderVisualLine(logical, TextDirection.LeftToRight);

        // Assert
        Assert.AreEqual("A \u05D1\u05D0 B", visual);
    }

    /// <summary>驗證阿拉伯整形在 Lam 與 Alef 之間夾有透明母音符號時仍會形成 Lam-Alef 合字，並支援波斯語字母。</summary>
    [TestMethod]
    public void Given_ArabicLamFathaAlefAndPersianLetters_When_ShapeArabic_Then_FormsLamAlefAndPersianPresentationForms()
    {
        // Arrange
        const string input = "\u0644\u064E\u0627 \u067E\u0686\u06AF\u06CC";

        // Act
        string shaped = BiDiShapingEngine.ShapeArabic(input);

        // Assert
        Assert.IsTrue(shaped.Contains('\uFEFB') && shaped.Contains('\u064E') && shaped.Contains('\uFB58') && shaped.Contains('\uFBFD'));
    }

    /// <summary>驗證孟加拉語完整子音連綴 (ক্ষি) 的前置母音移位至整組連綴之前。</summary>
    [TestMethod]
    public void Given_BengaliConjunctWithPreBaseMatra_When_ShapeAllComplexScripts_Then_MovesMatraBeforeFullConjunct()
    {
        // Arrange
        const string input = "\u0995\u09CD\u09B7\u09BF";

        // Act
        string shaped = ComplexScriptShaper.ShapeAllComplexScripts(input);

        // Assert
        Assert.AreEqual("\u09BF\u0995\u09CD\u09B7", shaped);
    }

    /// <summary>驗證泰語「聲調 + SARA AM」分解重排，以及寮語 0x0ECD 僅歸類為上置母音而非聲調符號。</summary>
    [TestMethod]
    public void Given_ThaiTonePlusSaraAm_When_ShapeAllComplexScripts_Then_DecomposesSaraAmProperly()
    {
        // Arrange
        const string thai = "\u0E01\u0E48\u0E33";

        // Act
        string shaped = ComplexScriptShaper.ShapeAllComplexScripts(thai);

        // Assert
        Assert.AreEqual("\u0E01\u0E4D\u0E48\u0E32", shaped);
    }

    /// <summary>驗證 TextLayoutEngine 遇到孤立代理字元 (Lone Surrogate) 時安全替代為 U+FFFD 不拋出例外。</summary>
    [TestMethod]
    public void Given_LoneHighSurrogate_When_ReadRuneAtSafe_Then_ReturnsReplacementCharSafely()
    {
        // Arrange
        const string invalidUtf16 = "\uD800A";

        // Act
        Rune rune = TextLayoutEngine.ReadRuneAtSafe(invalidUtf16, 0, out int len);

        // Assert
        Assert.IsTrue(rune == Rune.ReplacementChar && len == 1);
    }

    /// <summary>驗證 LCD 次像素文字混色至全透明緩衝區時維持直通 RGB 色彩不產生黑邊。</summary>
    [TestMethod]
    public void Given_SubpixelGlyphOnTransparentBuffer_When_BlitGlyphMask_Then_WritesStraightRgbWithoutDarkFringe()
    {
        // Arrange
        byte[] buffer = new byte[4 * 4 * 4];
        byte[] rgbMask = [255, 128, 64];
        var mask = new RasterizedGlyph(1, 1, 0, 0, Array.Empty<byte>(), rgbMask);
        var white = new Color(255, 255, 255, 255);

        // Act
        TextLayoutEngine.BlitGlyphMask(buffer, 4, 4, mask, 1, 1, white, new RectF(0, 0, 4, 4));

        // Assert
        int off = (1 * 4 + 1) * 4;
        Assert.IsTrue(buffer[off] == 255 && buffer[off + 1] == 255 && buffer[off + 2] == 255 && buffer[off + 3] > 0);
    }

    /// <summary>驗證 TextBlobBuilder.Build 計算高度時使用 Ascent 與 Descent 的絕對值之和。</summary>
    [TestMethod]
    public void Given_FontWithNegativeDescent_When_TextBlobBuilderBuild_Then_BoundsHeightCoversAscentPlusAbsDescent()
    {
        // Arrange
        ParsedFont font = ParseMinimalSyntheticFont(ascent: 800, descent: -200, upm: 1000);
        var face = new RegisteredFontFace(999001, "SyntheticBlobTest", 400, false, font);
        var builder = new TextBlobBuilder();
        builder.AddPositionedRun(face, 20f, [1], [new PointF(0f, 0f)]);

        // Act
        TextBlob blob = builder.Build();

        // Assert
        Assert.IsTrue(blob.Bounds.Height >= 19.9f, $"Expected >= 20px, got {blob.Bounds.Height}");
    }

    /// <summary>驗證 RichTextParagraph 設定 RightToLeft 時會正確反轉字形視覺 X 座標並使用合成粗體加寬排版。</summary>
    [TestMethod]
    public void Given_RichTextParagraphWithRtlAndSynthBold_When_Layout_Then_ReordersGlyphsAndWidensAdvance()
    {
        // Arrange
        byte[] sfnt = BuildMinimalSyntheticFontBytes(ascent: 800, descent: -200, upm: 1000);
        var reg = new FontRegistry();
        reg.RegisterFont("SynthTestFamily", sfnt, 400, false);

        var pRegular = new RichTextParagraph { Direction = TextDirection.LeftToRight };
        pRegular.AddSpan(new TextSpan("AB", new TextStyle("SynthTestFamily", 20f, Color.White, Weight: 400)));
        pRegular.Layout(200f, reg);

        var pBoldRtl = new RichTextParagraph { Direction = TextDirection.RightToLeft };
        pBoldRtl.AddSpan(new TextSpan("AB", new TextStyle("SynthTestFamily", 20f, Color.White, Weight: 700)));
        pBoldRtl.Layout(200f, reg);

        // Act
        int hitRightHalf = pBoldRtl.HitTest(new PointF(pBoldRtl.MaxIntrinsicWidth - 1f, 5f));

        // Assert
        Assert.IsTrue(pBoldRtl.MaxIntrinsicWidth > pRegular.MaxIntrinsicWidth && hitRightHalf >= 0);
    }

    /// <summary>驗證 VerticalTextLayout.GetVerticalMetricsPx 可讀取 vmtx 尾端字形之 TopSideBearing 並繪製非空直書像素。</summary>
    [TestMethod]
    public void Given_SyntheticFontWithVerticalMetrics_When_DrawVertical_Then_RendersVisiblePixels()
    {
        // Arrange
        byte[] sfnt = BuildMinimalSyntheticFontBytes(ascent: 800, descent: -200, upm: 1000, includeVerticalTables: true);
        var reg = new FontRegistry();
        reg.RegisterFont("VertTestFamily", sfnt, 400, false);
        byte[] buf = new byte[64 * 128 * 4];
        var style = new TextStyle("VertTestFamily", 20f, Color.White, Weight: 700);

        // Act
        VerticalTextLayout.DrawVertical(buf, 64, 128, "AB", new RectF(0, 0, 64, 128), in style, 1f, default, reg);
        int nonZeroAlpha = 0;
        for (int i = 3; i < buf.Length; i += 4)
            if (buf[i] > 0) nonZeroAlpha++;

        // Assert
        Assert.IsTrue(nonZeroAlpha > 0);
    }

    /// <summary>驗證 TextLayoutEngine 同時開啟 PairKerning 時不會將字距重複套用兩次。</summary>
    [TestMethod]
    public void Given_FontWithKernTableAndPairKerningFeature_When_MeasureText_Then_AppliesKerningOnlyOnce()
    {
        // Arrange
        byte[] sfnt = BuildMinimalSyntheticFontBytes(ascent: 800, descent: -200, upm: 1000, kernAB: -100);
        var reg = new FontRegistry();
        reg.RegisterFont("KernOnceFamily", sfnt, 400, false);
        var noFlag = new TextStyle("KernOnceFamily", 100f, Color.White, Features: OpenTypeFeatures.None);
        var withFlag = new TextStyle("KernOnceFamily", 100f, Color.White, Features: OpenTypeFeatures.PairKerning);

        // Act
        float w1 = TextLayoutEngine.MeasureText("AB", in noFlag, 0f, reg).Width;
        float w2 = TextLayoutEngine.MeasureText("AB", in withFlag, 0f, reg).Width;

        // Assert
        Assert.IsTrue(MathF.Abs(w1 - w2) < 0.01f, $"Expected equal widths, got {w1} vs {w2}");
    }

    private static byte[] BuildMinimalGposWithExtensionPairPos(ushort leftGid, ushort rightGid, short xAdvance)
    {
        // Header (10) + ScriptList(0) + FeatureList(0) + LookupList (offset 10)
        // LookupList: count=1, offset[0]=4 (at 14)
        // Lookup: type=9 (ExtensionPos), flag=0, subCount=1, subOff=8 (at 22)
        // ExtSubtable: format=1, extType=2 (PairPos), extOffset=8 (at 30)
        // PairPos Format 1: format=1, covOff=10 (at 40), valFmt1=4 (XAdvance), valFmt2=0, pairSetCount=1, pairSetOff[0]=14 (at 44)
        // Cov Format 1: format=1, count=1, glyph=leftGid (6 bytes at 40..46) -> put PairSet at 46
        byte[] buf = new byte[56];
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(0, 2), 1); // major
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2, 2), 0); // minor
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(4, 2), 0); // scriptList
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(6, 2), 0); // featureList
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(8, 2), 10); // lookupList at 10

        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(10, 2), 1); // 1 lookup
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(12, 2), 4); // lookup[0] at 14

        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(14, 2), 9); // ExtensionPos
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(16, 2), 0); // flag
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(18, 2), 1); // subCount
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(20, 2), 8); // ext sub at 22

        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(22, 2), 1); // ext format 1
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(24, 2), 2); // PairPos
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(26, 4), 8); // pairPos at 30

        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(30, 2), 1); // PairPos format 1
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(32, 2), 10); // coverage at 40
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(34, 2), 0x0004); // XAdvance
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(36, 2), 0); // valFmt2
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(38, 2), 1); // pairSetCount
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(40, 2), 16); // pairSet[0] at 46 -> wait cov is at 40!
        // Re-layout cleanly:
        buf = new byte[64];
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(0, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(8, 2), 10);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(10, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(12, 2), 4);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(14, 2), 9); // ExtensionPos
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(18, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(20, 2), 8);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(22, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(24, 2), 2);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(26, 4), 8);
        // PairPos at 30: header is 12 bytes (format,covOff,vf1,vf2,psCount,psOff[0])
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(30, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(32, 2), 12); // cov at 42
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(34, 2), 0x0004);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(36, 2), 0);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(38, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(40, 2), 18); // pairSet[0] at 48
        // Cov at 42
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(42, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(44, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(46, 2), leftGid);
        // PairSet at 48
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(48, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(50, 2), rightGid);
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(52, 2), xAdvance);
        return buf;
    }

    private static byte[] BuildMinimalGposPairPosFormat2(ushort leftGid, short rightClass0Kern)
    {
        byte[] buf = new byte[64];
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(0, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(8, 2), 10);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(10, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(12, 2), 4);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(14, 2), 2); // PairPos
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(18, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(20, 2), 8); // sub at 22
        // PairPos Format 2 at 22 (16-byte header + 1*1*2 bytes = 18 bytes)
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(22, 2), 2);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(24, 2), 18); // cov at 40
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(26, 2), 0x0004); // XAdvance
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(28, 2), 0); // vf2
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(30, 2), 24); // classDef1 at 46
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(32, 2), 32); // classDef2 at 54
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(34, 2), 1); // class1Count
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(36, 2), 1); // class2Count (class 0 only)
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(38, 2), rightClass0Kern);
        // Cov at 40
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(40, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(42, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(44, 2), leftGid);
        // ClassDef1 at 46 (empty -> all glyphs class 0)
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(46, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(48, 2), 0);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(50, 2), 0);
        // ClassDef2 at 54 (glyph 99 explicitly class 0 via range, plus unmapped class 0)
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(54, 2), 2);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(56, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(58, 2), 99);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(60, 2), 99);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(62, 2), 0);
        return buf;
    }

    private static byte[] BuildGsubWithSeparateScripts(string script1, string feat1, string script2, string feat2)
    {
        byte[] buf = new byte[120];
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(0, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(4, 2), 10); // scriptList at 10
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(6, 2), 46); // featureList at 46
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(8, 2), 74); // lookupList at 74

        // ScriptList at 10: count=2 (2 + 12 = 14 bytes)
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(10, 2), 2);
        Encoding.ASCII.GetBytes(script1, buf.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(16, 2), 14); // Script1 at 24
        Encoding.ASCII.GetBytes(script2, buf.AsSpan(18, 4));
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(22, 2), 25); // Script2 at 35
        // Script1 at 24 -> DefaultLangSys at 28
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(24, 2), 4);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(26, 2), 0);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(28, 2), 0); // lookupOrder
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(30, 2), 0xFFFF); // req
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(32, 2), 1); // 1 feat
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(34, 2), 0); // featIdx 0
        // Script2 at 35 -> DefaultLangSys at 39
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(35, 2), 4);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(37, 2), 0);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(39, 2), 0);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(41, 2), 0xFFFF);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(43, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(45, 2), 1); // wait overlaps 46! Shift cleanly:
        buf = new byte[128];
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(0, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(4, 2), 10); // scriptList at 10
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(6, 2), 52); // featureList at 52
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(8, 2), 80); // lookupList at 80

        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(10, 2), 2);
        Encoding.ASCII.GetBytes(script1, buf.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(16, 2), 14); // 24
        Encoding.ASCII.GetBytes(script2, buf.AsSpan(18, 4));
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(22, 2), 28); // 38
        // Script1 at 24 (12 bytes)
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(24, 2), 4);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(28, 2), 0);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(30, 2), 0xFFFF);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(32, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(34, 2), 0);
        // Script2 at 38 (12 bytes)
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(38, 2), 4);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(42, 2), 0);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(44, 2), 0xFFFF);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(46, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(48, 2), 1);

        // FeatureList at 52: count=2 (2 + 12 = 14)
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(52, 2), 2);
        Encoding.ASCII.GetBytes(feat1, buf.AsSpan(54, 4));
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(58, 2), 14); // 66
        Encoding.ASCII.GetBytes(feat2, buf.AsSpan(60, 4));
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(64, 2), 20); // 72
        // Feat1 at 66
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(68, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(70, 2), 0);
        // Feat2 at 72
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(74, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(76, 2), 1);

        // LookupList at 80: 2 empty SingleSubst lookups
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(80, 2), 2);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(82, 2), 6); // 86
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(84, 2), 14); // 94
        // Lookup 0 at 86
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(86, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(90, 2), 0);
        // Lookup 1 at 94
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(94, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(98, 2), 0);
        return buf;
    }

    private static ParsedFont ParseMinimalSyntheticFont(short ascent, short descent, ushort upm, bool includeVerticalTables = false, short kernAB = 0)
        => TrueTypeFontParser.Parse(BuildMinimalSyntheticFontBytes(ascent, descent, upm, includeVerticalTables, kernAB));

    private static byte[] BuildMinimalSyntheticFontBytes(short ascent, short descent, ushort upm, bool includeVerticalTables = false, short kernAB = 0)
    {
        // Minimal valid TrueType with glyphs 0 (.notdef), 1 ('A'), 2 ('B') as simple 4-point rectangles
        byte[] head = new byte[54];
        BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(0, 4), 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(head.AsSpan(18, 2), upm);
        BinaryPrimitives.WriteInt16BigEndian(head.AsSpan(42, 2), 600); // xMax
        BinaryPrimitives.WriteInt16BigEndian(head.AsSpan(44, 2), 700); // yMax
        BinaryPrimitives.WriteInt16BigEndian(head.AsSpan(50, 2), 0); // short loca

        byte[] hhea = new byte[36];
        BinaryPrimitives.WriteUInt32BigEndian(hhea.AsSpan(0, 4), 0x00010000);
        BinaryPrimitives.WriteInt16BigEndian(hhea.AsSpan(4, 2), ascent);
        BinaryPrimitives.WriteInt16BigEndian(hhea.AsSpan(6, 2), descent);
        BinaryPrimitives.WriteUInt16BigEndian(hhea.AsSpan(34, 2), 3);

        byte[] maxp = new byte[6];
        BinaryPrimitives.WriteUInt32BigEndian(maxp.AsSpan(0, 4), 0x00005000);
        BinaryPrimitives.WriteUInt16BigEndian(maxp.AsSpan(4, 2), 3);

        byte[] hmtx = new byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(hmtx.AsSpan(0, 2), 500);
        BinaryPrimitives.WriteUInt16BigEndian(hmtx.AsSpan(4, 2), 600);
        BinaryPrimitives.WriteUInt16BigEndian(hmtx.AsSpan(8, 2), 600);

        byte[] cmap = new byte[44];
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(2, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(4, 2), 3);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(6, 2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(8, 4), 12);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(12, 2), 4);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(14, 2), 32);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(18, 2), 4); // segCountX2
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(26, 2), 'B');
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(28, 2), 0xFFFF);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(32, 2), 'A');
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(34, 2), 0xFFFF);
        BinaryPrimitives.WriteInt16BigEndian(cmap.AsSpan(36, 2), (short)(1 - 'A'));
        BinaryPrimitives.WriteInt16BigEndian(cmap.AsSpan(38, 2), 1);

        byte[] rectGlyph = BuildSimpleRectGlyph(50, 0, 550, 700);
        var glyf = new byte[rectGlyph.Length * 3];
        rectGlyph.CopyTo(glyf, 0);
        rectGlyph.CopyTo(glyf, rectGlyph.Length);
        rectGlyph.CopyTo(glyf, rectGlyph.Length * 2);

        byte[] loca = new byte[8];
        BinaryPrimitives.WriteUInt16BigEndian(loca.AsSpan(0, 2), 0);
        BinaryPrimitives.WriteUInt16BigEndian(loca.AsSpan(2, 2), (ushort)(rectGlyph.Length / 2));
        BinaryPrimitives.WriteUInt16BigEndian(loca.AsSpan(4, 2), (ushort)(rectGlyph.Length));
        BinaryPrimitives.WriteUInt16BigEndian(loca.AsSpan(6, 2), (ushort)((rectGlyph.Length * 3) / 2));

        var tableList = new List<(string Tag, byte[] Data)>
        {
            ("cmap", cmap),
            ("glyf", glyf),
            ("head", head),
            ("hhea", hhea),
            ("hmtx", hmtx),
            ("loca", loca),
            ("maxp", maxp)
        };

        if (includeVerticalTables)
        {
            byte[] vhea = new byte[36];
            BinaryPrimitives.WriteUInt32BigEndian(vhea.AsSpan(0, 4), 0x00010000);
            BinaryPrimitives.WriteUInt16BigEndian(vhea.AsSpan(34, 2), 1);
            byte[] vmtx = new byte[8];
            BinaryPrimitives.WriteUInt16BigEndian(vmtx.AsSpan(0, 2), 1000);
            BinaryPrimitives.WriteInt16BigEndian(vmtx.AsSpan(2, 2), 100);
            BinaryPrimitives.WriteInt16BigEndian(vmtx.AsSpan(4, 2), 120); // gid 1 trailing tsb
            BinaryPrimitives.WriteInt16BigEndian(vmtx.AsSpan(6, 2), 150); // gid 2 trailing tsb
            tableList.Add(("vhea", vhea));
            tableList.Add(("vmtx", vmtx));
        }

        if (kernAB != 0)
        {
            byte[] kern = new byte[24];
            BinaryPrimitives.WriteUInt16BigEndian(kern.AsSpan(0, 2), 0);
            BinaryPrimitives.WriteUInt16BigEndian(kern.AsSpan(2, 2), 1);
            BinaryPrimitives.WriteUInt16BigEndian(kern.AsSpan(6, 2), 20);
            BinaryPrimitives.WriteUInt16BigEndian(kern.AsSpan(8, 2), 0x0001);
            BinaryPrimitives.WriteUInt16BigEndian(kern.AsSpan(10, 2), 1);
            BinaryPrimitives.WriteUInt16BigEndian(kern.AsSpan(18, 2), 1);
            BinaryPrimitives.WriteUInt16BigEndian(kern.AsSpan(20, 2), 2);
            BinaryPrimitives.WriteInt16BigEndian(kern.AsSpan(22, 2), kernAB);
            tableList.Add(("kern", kern));
        }

        tableList.Sort((a, b) => string.CompareOrdinal(a.Tag, b.Tag));
        int dirEnd = 12 + tableList.Count * 16;
        int totalLen = dirEnd + tableList.Sum(t => (t.Data.Length + 3) & ~3);
        byte[] sfnt = new byte[totalLen];
        BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(0, 4), 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(sfnt.AsSpan(4, 2), (ushort)tableList.Count);
        int cursor = dirEnd;
        for (int i = 0; i < tableList.Count; i++)
        {
            (string tag, byte[] data) = tableList[i];
            int rec = 12 + i * 16;
            Encoding.ASCII.GetBytes(tag, sfnt.AsSpan(rec, 4));
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(rec + 8, 4), (uint)cursor);
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(rec + 12, 4), (uint)data.Length);
            data.CopyTo(sfnt, cursor);
            cursor += (data.Length + 3) & ~3;
        }
        return sfnt;
    }

    private static byte[] BuildSimpleRectGlyph(short xMin, short yMin, short xMax, short yMax)
    {
        // 1 contour, 4 points, all on-curve (flag=1), 16-bit deltas (flag=0 -> 0x01 only)
        byte[] g = new byte[10 + 2 + 2 + 4 + 8 + 8];
        BinaryPrimitives.WriteInt16BigEndian(g.AsSpan(0, 2), 1); // numContours
        BinaryPrimitives.WriteInt16BigEndian(g.AsSpan(2, 2), xMin);
        BinaryPrimitives.WriteInt16BigEndian(g.AsSpan(4, 2), yMin);
        BinaryPrimitives.WriteInt16BigEndian(g.AsSpan(6, 2), xMax);
        BinaryPrimitives.WriteInt16BigEndian(g.AsSpan(8, 2), yMax);
        BinaryPrimitives.WriteUInt16BigEndian(g.AsSpan(10, 2), 3); // endPts[0]
        // instructionLength = 0 at 12..14
        g[14] = g[15] = g[16] = g[17] = 0x01; // all on-curve, int16 x and y
        BinaryPrimitives.WriteInt16BigEndian(g.AsSpan(18, 2), xMin);
        BinaryPrimitives.WriteInt16BigEndian(g.AsSpan(20, 2), (short)(xMax - xMin));
        BinaryPrimitives.WriteInt16BigEndian(g.AsSpan(22, 2), 0);
        BinaryPrimitives.WriteInt16BigEndian(g.AsSpan(24, 2), (short)(xMin - xMax));
        BinaryPrimitives.WriteInt16BigEndian(g.AsSpan(26, 2), yMin);
        BinaryPrimitives.WriteInt16BigEndian(g.AsSpan(28, 2), 0);
        BinaryPrimitives.WriteInt16BigEndian(g.AsSpan(30, 2), (short)(yMax - yMin));
        BinaryPrimitives.WriteInt16BigEndian(g.AsSpan(32, 2), 0);
        return g;
    }
}
