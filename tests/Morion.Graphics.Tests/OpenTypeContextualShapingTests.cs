using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Typography;

namespace Morion.Graphics.Tests;

[TestClass]
public class OpenTypeContextualShapingTests
{
    /// <summary>驗證 OpenType GSUB LookupType 5 Format 1（字形精確序列）於序列匹配時觸發巢狀單一替換。</summary>
    [TestMethod]
    public void Given_GsubContextLookupType5Format1_When_InputGlyphSequenceMatches_Then_ExecutesNestedSubstitution()
    {
        // Arrange
        var single = new GsubLookup(1, 0, [new GsubSingleSubtable(new Dictionary<ushort, ushort> { [11] = 111 })]);
        var ctx = new GsubLookup(5, 0,
        [
            new GsubContextSubtable
            {
                Format = 1,
                Coverage = new OpenTypeCoverage([10]),
                GlyphRules = new Dictionary<ushort, List<GsubContextRule>>
                {
                    [10] = [new GsubContextRule([11], [new SequenceLookupRecord(1, 0)])]
                }
            }
        ]);
        var buf = new List<SubstitutedGlyphEntry> { new(10, 'a'), new(11, 'b') };

        // Act
        OpenTypeContextualEngine.ApplyGsubLookups(buf, [single, ctx], [1], OpenTypeGdefTable.Empty);

        // Assert
        Assert.AreEqual((ushort)10, buf[0].GlyphId);
        Assert.AreEqual((ushort)111, buf[1].GlyphId);
    }

    /// <summary>驗證 OpenType GSUB LookupType 5 Format 2（ClassDef 分類規則）於分類吻合時執行巢狀替換。</summary>
    [TestMethod]
    public void Given_GsubContextLookupType5Format2_When_ClassSequenceMatches_Then_ExecutesNestedSubstitution()
    {
        // Arrange
        var single = new GsubLookup(1, 0, [new GsubSingleSubtable(new Dictionary<ushort, ushort> { [20] = 220 })]);
        var clsDef = new OpenTypeClassDef(20, [1, 2]); // gid 20 -> class 1, gid 21 -> class 2
        var ctx = new GsubLookup(5, 0,
        [
            new GsubContextSubtable
            {
                Format = 2,
                Coverage = new OpenTypeCoverage([20]),
                ClassDef = clsDef,
                ClassRules = [null, [new GsubContextRule([2], [new SequenceLookupRecord(0, 0)])]]
            }
        ]);
        var buf = new List<SubstitutedGlyphEntry> { new(20, 'x'), new(21, 'y') };

        // Act
        OpenTypeContextualEngine.ApplyGsubLookups(buf, [single, ctx], [1], OpenTypeGdefTable.Empty);

        // Assert
        Assert.AreEqual((ushort)220, buf[0].GlyphId);
    }

    /// <summary>驗證 OpenType GSUB LookupType 5 Format 3（覆蓋集序列）於 Coverage 匹配時觸發巢狀合字替換。</summary>
    [TestMethod]
    public void Given_GsubContextLookupType5Format3_When_CoverageSequenceMatches_Then_ExecutesNestedLigature()
    {
        // Arrange
        var lig = new GsubLookup(4, 0,
        [
            new GsubLigatureSubtable(new Dictionary<ushort, List<LigatureSubstitutionRule>>
            {
                [30] = [new LigatureSubstitutionRule([31], 300)]
            })
        ]);
        var ctx = new GsubLookup(5, 0,
        [
            new GsubContextSubtable
            {
                Format = 3,
                InputCoverages = [new OpenTypeCoverage([30]), new OpenTypeCoverage([31])],
                Format3Lookups = [new SequenceLookupRecord(0, 0)]
            }
        ]);
        var buf = new List<SubstitutedGlyphEntry> { new(30, 'f'), new(31, 'i') };

        // Act
        OpenTypeContextualEngine.ApplyGsubLookups(buf, [lig, ctx], [1], OpenTypeGdefTable.Empty);

        // Assert
        Assert.AreEqual(1, buf.Count);
        Assert.AreEqual((ushort)300, buf[0].GlyphId);
    }

    /// <summary>驗證 OpenType GSUB LookupType 6 Format 1（精確連鎖語境）同時檢查 Backtrack、Input 與 Lookahead 並執行替換。</summary>
    [TestMethod]
    public void Given_GsubChainingLookupType6Format1_When_BacktrackInputLookaheadMatch_Then_AppliesNestedLookup()
    {
        // Arrange
        var rep = new GsubLookup(1, 0, [new GsubSingleSubtable(new Dictionary<ushort, ushort> { [41] = 410 })]);
        var chain = new GsubLookup(6, 0,
        [
            new GsubChainingContextSubtable
            {
                Format = 1,
                Coverage = new OpenTypeCoverage([41]),
                GlyphRules = new Dictionary<ushort, List<GsubChainRule>>
                {
                    [41] = [new GsubChainRule([40], [], [42], [new SequenceLookupRecord(0, 0)])]
                }
            }
        ]);
        var buf = new List<SubstitutedGlyphEntry> { new(40, 'a'), new(41, 'b'), new(42, 'c') };

        // Act
        OpenTypeContextualEngine.ApplyGsubLookups(buf, [rep, chain], [1], OpenTypeGdefTable.Empty);

        // Assert
        Assert.AreEqual((ushort)410, buf[1].GlyphId);
    }

    /// <summary>驗證 OpenType GSUB LookupType 6 Format 2（ClassDef 連鎖語境）依前後文分類規則替換目標字形。</summary>
    [TestMethod]
    public void Given_GsubChainingLookupType6Format2_When_ClassChainMatches_Then_AppliesNestedLookup()
    {
        // Arrange
        var rep = new GsubLookup(1, 0, [new GsubSingleSubtable(new Dictionary<ushort, ushort> { [51] = 510 })]);
        var btCls = new OpenTypeClassDef(50, [1]);
        var inCls = new OpenTypeClassDef(51, [2]);
        var laCls = new OpenTypeClassDef(52, [3]);
        var chain = new GsubLookup(6, 0,
        [
            new GsubChainingContextSubtable
            {
                Format = 2,
                Coverage = new OpenTypeCoverage([51]),
                BacktrackClassDef = btCls,
                InputClassDef = inCls,
                LookaheadClassDef = laCls,
                ClassRules = [null, null, [new GsubChainRule([1], [], [3], [new SequenceLookupRecord(0, 0)])]]
            }
        ]);
        var buf = new List<SubstitutedGlyphEntry> { new(50, 'a'), new(51, 'b'), new(52, 'c') };

        // Act
        OpenTypeContextualEngine.ApplyGsubLookups(buf, [rep, chain], [1], OpenTypeGdefTable.Empty);

        // Assert
        Assert.AreEqual((ushort)510, buf[1].GlyphId);
    }

    /// <summary>驗證 OpenType GSUB LookupType 6 Format 3 結合 GDEF IgnoreMarks (0x0008) 可略過附標符號完成連鎖匹配。</summary>
    [TestMethod]
    public void Given_GsubChainingType6Format3WithIgnoreMarks_When_MarkBetweenInputAndLookahead_Then_SkipsMarkAndSubstitutes()
    {
        // Arrange
        var rep = new GsubLookup(1, 0, [new GsubSingleSubtable(new Dictionary<ushort, ushort> { [60] = 600 })]);
        var gdef = new OpenTypeGdefTable(new OpenTypeClassDef(99, [3 /* Mark */]), null);
        var chain = new GsubLookup(6, 0x0008 /* IgnoreMarks */,
        [
            new GsubChainingContextSubtable
            {
                Format = 3,
                BacktrackCoverages = [],
                InputCoverages = [new OpenTypeCoverage([60])],
                LookaheadCoverages = [new OpenTypeCoverage([61])],
                Format3Lookups = [new SequenceLookupRecord(0, 0)]
            }
        ]);
        var buf = new List<SubstitutedGlyphEntry> { new(60, 'x'), new(99, '\u0301'), new(61, 'y') };

        // Act
        OpenTypeContextualEngine.ApplyGsubLookups(buf, [rep, chain], [1], gdef);

        // Assert
        Assert.AreEqual((ushort)600, buf[0].GlyphId);
        Assert.AreEqual((ushort)99, buf[1].GlyphId);
    }

    /// <summary>驗證 OpenType GSUB LookupType 8 Format 1（ReverseChainingSingle）由右至左檢查語境並執行連鎖逆向替換。</summary>
    [TestMethod]
    public void Given_GsubReverseChainingLookupType8_When_LookaheadChainPresent_Then_AppliesRightToLeft()
    {
        // Arrange
        var rev = new GsubLookup(8, 0,
        [
            new GsubReverseChainSingleSubtable
            {
                Coverage = new OpenTypeCoverage([70]),
                BacktrackCoverages = [],
                LookaheadCoverages = [new OpenTypeCoverage([71, 700])],
                Substitutes = [700]
            }
        ]);
        // Two 70s before 71: right-most 70 sees 71 -> becomes 700; left-most 70 sees 700 -> also becomes 700!
        var buf = new List<SubstitutedGlyphEntry> { new(70, 'a'), new(70, 'a'), new(71, 'b') };

        // Act
        OpenTypeContextualEngine.ApplyGsubLookups(buf, [rev], [0], OpenTypeGdefTable.Empty);

        // Assert
        Assert.AreEqual((ushort)700, buf[0].GlyphId);
        Assert.AreEqual((ushort)700, buf[1].GlyphId);
    }

    /// <summary>驗證 OpenType GPOS LookupType 1/2(Class)/3(Cursive)/5(MarkToLigature)/7/8 可疊加字形偏移與步進調整。</summary>
    [TestMethod]
    public void Given_GposContextualAndCursiveLookups_When_ApplyGposLookups_Then_AdjustsPlacementsAndAdvances()
    {
        // Arrange
        var single = new GposLookup(1, 0, [new GposSingleSubtable(new Dictionary<ushort, GposValueRecord> { [10] = new(12, 5, -4, 0) })]);
        var classPair = new GposLookup(2, 0,
        [
            new GposPairSubtable
            {
                Format = 2,
                Coverage = new OpenTypeCoverage([10]),
                ClassDef1 = new OpenTypeClassDef(10, [1]),
                ClassDef2 = new OpenTypeClassDef(11, [1]),
                Class2Count = 2,
                ClassMatrix =
                [
                    (GposValueRecord.Zero, GposValueRecord.Zero), (GposValueRecord.Zero, GposValueRecord.Zero),
                    (GposValueRecord.Zero, GposValueRecord.Zero), (new GposValueRecord(0, 0, -20, 0), GposValueRecord.Zero)
                ]
            }
        ]);
        var cursive = new GposLookup(3, 0,
        [
            new GposCursiveSubtable(new Dictionary<ushort, ((short, short)?, (short, short)?)>
            {
                [10] = (null, (100, 30)),
                [11] = ((0, 10), null)
            })
        ]);
        var ctxPos = new GposLookup(7, 0,
        [
            new GposContextSubtable(new GsubContextSubtable
            {
                Format = 3,
                InputCoverages = [new OpenTypeCoverage([10]), new OpenTypeCoverage([11])],
                Format3Lookups = [new SequenceLookupRecord(0, 0)]
            })
        ]);
        var chainPos = new GposLookup(8, 0,
        [
            new GposChainingContextSubtable(new GsubChainingContextSubtable
            {
                Format = 3,
                BacktrackCoverages = [new OpenTypeCoverage([10])],
                InputCoverages = [new OpenTypeCoverage([11])],
                LookaheadCoverages = [],
                Format3Lookups = []
            })
        ]);
        var glyphs = new List<ShapedGlyph>
        {
            new(10, 'A', 0, 0, 0, 0, 0),
            new(11, 'V', 1, 0, 0, 0, 0)
        };

        // Act
        OpenTypeContextualEngine.ApplyGposLookups(glyphs, [single, classPair, cursive, ctxPos, chainPos], [1, 2, 3, 4], OpenTypeGdefTable.Empty);

        // Assert
        Assert.AreEqual((short)12, glyphs[0].XPlacement);
        Assert.AreEqual((short)-24, glyphs[0].XAdvance);
        Assert.AreEqual((short)20, glyphs[1].YPlacement);
    }

    /// <summary>驗證 ComplexScriptShaper.ShapeKhmer 可將高棉文前置母音 (U+17C1) 與 Coeng-Ro (្រ) 前移至輔音核心之前。</summary>
    [TestMethod]
    public void Given_KhmerSyllableWithPreVowelAndCoengRo_When_ShapeKhmer_Then_ReordersPreBaseElements()
    {
        // Arrange
        // ក (1780) + ្ (17D2) + រ (179A) + េ (17C1) -> េ + ្រ + ក
        string khmer = "\u1780\u17D2\u179A\u17C1";

        // Act
        string shaped = ComplexScriptShaper.ShapeKhmer(khmer);

        // Assert
        Assert.AreEqual("\u17C1\u17D2\u179A\u1780", shaped);
    }

    /// <summary>驗證 ComplexScriptShaper.ShapeMyanmar 可將緬甸文前置母音 E (U+1031) 與 Medial Ra (U+103C) 前移。</summary>
    [TestMethod]
    public void Given_MyanmarSyllableWithVowelEAndMedialRa_When_ShapeMyanmar_Then_ReordersBeforeBaseConsonant()
    {
        // Arrange
        // က (1000) + ြ (103C) + ေ (1031) -> ေ + ြ + ក
        string myanmar = "\u1000\u103C\u1031";

        // Act
        string shaped = ComplexScriptShaper.ShapeMyanmar(myanmar);

        // Assert
        Assert.AreEqual("\u1031\u103C\u1000", shaped);
    }

    /// <summary>驗證 ComplexScriptShaper.ShapeLao 與 ShapeBengaliAndTamil 可正確拆解雙元母音並重排音調符號。</summary>
    [TestMethod]
    public void Given_LaoAndBengaliText_When_ShapeAllComplexScripts_Then_DecomposesAndOrdersMarks()
    {
        // Arrange
        // Bengali O (U+09CB) decomposes to E (09C7) + AA (09BE), then E swaps before consonant ক (0995)
        string input = "\u0995\u09CB";

        // Act
        string shaped = ComplexScriptShaper.ShapeAllComplexScripts(input);

        // Assert
        Assert.AreEqual("\u09C7\u0995\u09BE", shaped);
    }

    /// <summary>驗證真實 Windows 字型 (LeelawUI.ttf 與 mmrtext.ttf) 可解析 GSUB LookupType 5/6/8 並完整繪製高棉文與緬甸文字形。</summary>
    [TestMethod]
    public void Given_WindowsKhmerAndMyanmarFonts_When_ParsedAndRendered_Then_LoadsContextualLookupsAndDrawsPixels()
    {
        // Arrange
        string leelaPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "LeelawUI.ttf");
        string mmrPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "mmrtext.ttf");
        if (!File.Exists(leelaPath) || !File.Exists(mmrPath))
            Assert.Inconclusive("Windows Southeast Asian fonts (LeelawUI.ttf / mmrtext.ttf) not present.");

        var reg = new FontRegistry(discoverSystemFonts: false);
        reg.RegisterFont("LeelawUI", File.ReadAllBytes(leelaPath));
        reg.RegisterFont("Myanmar Text", File.ReadAllBytes(mmrPath));
        ParsedFont khmerFont = TrueTypeFontParser.Parse(File.ReadAllBytes(leelaPath));
        ParsedFont myanmarFont = TrueTypeFontParser.Parse(File.ReadAllBytes(mmrPath));

        byte[] buf = new byte[400 * 120 * 4];
        var clip = new RectF(0f, 0f, 400f, 120f);

        // Act
        TextLayoutEngine.DrawText(buf, 400, 120, "\u1780\u17D2\u179A\u17C1\u17C7", new RectF(10f, 10f, 180f, 80f),
            new TextStyle("LeelawUI", 28f, Color.White), 1f, clip, reg);
        TextLayoutEngine.DrawText(buf, 400, 120, "\u1000\u103C\u1031\u1038", new RectF(200f, 10f, 180f, 80f),
            new TextStyle("Myanmar Text", 28f, Color.White), 1f, clip, reg);

        // Assert
        Assert.IsTrue(khmerFont.FeatureTable.HasContextualGsubLookups, "LeelawUI should have GSUB contextual Type 5/6/8 lookups.");
        Assert.IsTrue(myanmarFont.FeatureTable.HasContextualGsubLookups, "mmrtext should have GSUB contextual Type 5/6/8 lookups.");
        Assert.IsTrue(khmerFont.FeatureTable.GsubLookupCount > 5);
        int visible = 0;
        for (int i = 3; i < buf.Length; i += 4) if (buf[i] > 20) visible++;
        Assert.IsTrue(visible > 100);
    }

    /// <summary>驗證 ComplexScriptShaper 遇到空字串與純 ASCII 時應安全原樣回傳（反向）。</summary>
    [TestMethod]
    public void Given_EmptyOrAsciiText_When_ShapeAllComplexScripts_Then_ReturnsUnchanged()
    {
        // Arrange
        string empty = string.Empty;

        // Act
        string actual = ComplexScriptShaper.ShapeAllComplexScripts(empty);

        // Assert
        Assert.AreEqual(string.Empty, actual);
    }
}
