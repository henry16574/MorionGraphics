using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Imaging;
using Morion.Graphics.Typography;

namespace Morion.Graphics.Tests;

/// <summary>驗證字型解析、WOFF1/2 重建、登錄回退、光柵化快取、字型子集化與彩色字型渲染回歸測試。</summary>
[TestClass]
public sealed class FontParsingAndColorFontsRegressionTests
{
    /// <summary>驗證 WOFF2 §5.1 36 位元組標頭、4 位元組對齊 bboxBitmap、§5.4 transformed hmtx 與整體 checkSumAdjustment。</summary>
    [TestMethod]
    public void Given_Woff2WithTransformedGlyfAndHmtx_When_DecodeWoff2_Then_ReconstructsLsbAndValidChecksum()
    {
        // Arrange
        byte[] woff2 = BuildWoff2WithTransformedGlyfAndHmtx();

        // Act
        byte[] sfnt = WoffFontDecoder.DecodeWoff2(woff2);
        ParsedFont font = TrueTypeFontParser.Parse(sfnt);

        // Assert
        Assert.AreEqual(2, font.NumGlyphs);
        Assert.AreEqual((ushort)600, font.AdvanceWidths[0]);
        Assert.AreEqual((short)0, font.LeftSideBearings[0]);
        Assert.AreEqual((short)120, font.LeftSideBearings[1]);
        Assert.AreEqual(0xB1B0AFBAu, ComputeWholeChecksum(sfnt));
    }

    /// <summary>驗證 WOFF2 UIntBase128 含前導零位元組時應拋出 InvalidDataException。</summary>
    [TestMethod]
    public void Given_Woff2WithBase128LeadingZero_When_DecodeWoff2_Then_ThrowsInvalidDataException()
    {
        // Arrange
        byte[] woff2 = new byte[64];
        "wOF2"u8.CopyTo(woff2.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32BigEndian(woff2.AsSpan(4, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt16BigEndian(woff2.AsSpan(12, 2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(woff2.AsSpan(16, 4), 1024);
        woff2[48] = 0x00; // cmap
        woff2[49] = 0x80; // invalid leading zero in UIntBase128

        // Act
        Action act = () => WoffFontDecoder.DecodeWoff2(woff2);

        // Assert
        Assert.ThrowsException<InvalidDataException>(act);
    }

    /// <summary>驗證 WOFF2 轉換後 glyf triplet 串流遭截斷時應拋出 InvalidDataException。</summary>
    [TestMethod]
    public void Given_TruncatedWoff2TripletStream_When_DecodeWoff2_Then_ThrowsInvalidDataException()
    {
        // Arrange
        byte[] nContours = [0, 0, 0, 1];
        byte[] nPoints = [1];
        byte[] flags = [127]; // requires 4 bytes in glyphS
        byte[] glyphS = [0, 1]; // truncated
        byte[] bboxS = new byte[4];
        byte[] txGlyf = new byte[36 + nContours.Length + nPoints.Length + flags.Length + glyphS.Length + bboxS.Length];
        BinaryPrimitives.WriteUInt16BigEndian(txGlyf.AsSpan(4, 2), 2);
        BinaryPrimitives.WriteUInt16BigEndian(txGlyf.AsSpan(6, 2), 0);
        BinaryPrimitives.WriteUInt32BigEndian(txGlyf.AsSpan(8, 4), (uint)nContours.Length);
        BinaryPrimitives.WriteUInt32BigEndian(txGlyf.AsSpan(12, 4), (uint)nPoints.Length);
        BinaryPrimitives.WriteUInt32BigEndian(txGlyf.AsSpan(16, 4), (uint)flags.Length);
        BinaryPrimitives.WriteUInt32BigEndian(txGlyf.AsSpan(20, 4), (uint)glyphS.Length);
        BinaryPrimitives.WriteUInt32BigEndian(txGlyf.AsSpan(28, 4), (uint)bboxS.Length);
        int off = 36;
        nContours.CopyTo(txGlyf.AsSpan(off)); off += nContours.Length;
        nPoints.CopyTo(txGlyf.AsSpan(off)); off += nPoints.Length;
        flags.CopyTo(txGlyf.AsSpan(off)); off += flags.Length;
        glyphS.CopyTo(txGlyf.AsSpan(off)); off += glyphS.Length;
        bboxS.CopyTo(txGlyf.AsSpan(off));

        // Act
        Action act = () => Woff2GlyfReconstructor.ReconstructGlyfAndLoca(txGlyf);

        // Assert
        Assert.ThrowsException<InvalidDataException>(act);
    }

    /// <summary>驗證 WOFF 1.0 宣稱超過 64MB 解壓表長度或壓縮流截斷時應拋出 InvalidDataException。</summary>
    [TestMethod]
    public void Given_Woff1WithExcessiveOrigLen_When_DecodeWoff1_Then_ThrowsInvalidDataException()
    {
        // Arrange
        byte[] woff = new byte[64];
        "wOFF"u8.CopyTo(woff.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32BigEndian(woff.AsSpan(4, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt16BigEndian(woff.AsSpan(12, 2), 1);
        "head"u8.CopyTo(woff.AsSpan(44, 4));
        BinaryPrimitives.WriteUInt32BigEndian(woff.AsSpan(48, 4), 64);
        BinaryPrimitives.WriteUInt32BigEndian(woff.AsSpan(52, 4), 0);
        BinaryPrimitives.WriteUInt32BigEndian(woff.AsSpan(56, 4), 100_000_000u);

        // Act
        Action act = () => WoffFontDecoder.DecodeWoff1(woff);

        // Assert
        Assert.ThrowsException<InvalidDataException>(act);
    }

    /// <summary>驗證不同 FontRegistry 實例註冊字型時產生的 FontId 全域唯一且不碰撞。</summary>
    [TestMethod]
    public void Given_TwoSeparateFontRegistries_When_RegisterSameFont_Then_ProducesDistinctGlobalFontIds()
    {
        // Arrange
        byte[] ttf = BuildMinimalSfnt(BuildSimpleRectGlyf(100, 100, 500, 600));
        var regA = new FontRegistry(discoverSystemFonts: false);
        var regB = new FontRegistry(discoverSystemFonts: false);

        // Act
        RegisteredFontFace faceA = regA.RegisterFont("TestA", ttf);
        RegisteredFontFace faceB = regB.RegisterFont("TestB", ttf);

        // Assert
        Assert.AreNotEqual(faceA.FontId, faceB.FontId);
    }

    /// <summary>驗證 FontRegistry 精確區分 Emoji/符號與 CJK 碼位範圍。</summary>
    [TestMethod]
    public void Given_CjkAndEmojiCodePoints_When_ClassifyCodePoints_Then_DistinguishesEmojiFromCjk()
    {
        // Arrange
        const int cjkCp = '漢';
        const int emojiCp = 0x1F600;

        // Act
        bool cjkIsCjk = FontRegistry.IsCjkCodePoint(cjkCp);
        bool emojiIsCjk = FontRegistry.IsCjkCodePoint(emojiCp);
        bool emojiIsEmoji = FontRegistry.IsEmojiOrSymbolCodePoint(emojiCp);

        // Assert
        Assert.IsTrue(cjkIsCjk);
        Assert.IsFalse(emojiIsCjk);
        Assert.IsTrue(emojiIsEmoji);
    }

    /// <summary>驗證 TrueTypeGlyphRasterizer 變異座標雜湊可區分同字重但不同非 wght 軸之快取鍵。</summary>
    [TestMethod]
    public void Given_DifferentNonWeightVariationCoords_When_ComputeVariationCoordsHash_Then_ProducesDistinctHashes()
    {
        // Arrange
        float[] coordsNarrow = [0f, -0.75f];
        float[] coordsWide = [0f, 0.75f];

        // Act
        ulong hNarrow = TrueTypeGlyphRasterizer.ComputeVariationCoordsHash(coordsNarrow, 400);
        ulong hWide = TrueTypeGlyphRasterizer.ComputeVariationCoordsHash(coordsWide, 400);
        ulong hNone = TrueTypeGlyphRasterizer.ComputeVariationCoordsHash(null, 400);

        // Assert
        Assert.AreNotEqual(0UL, hNarrow);
        Assert.AreNotEqual(hNarrow, hWide);
        Assert.AreEqual(0UL, hNone);
    }

    /// <summary>驗證次像素 LCD 模式下啟用 synthBold 會確實加粗 RGB 次像素遮罩。</summary>
    [TestMethod]
    public void Given_SubpixelAntialiasMode_When_RasterizedWithSynthBold_Then_SubpixelRgbEnergyIncreases()
    {
        // Arrange
        ParsedFont font = TrueTypeFontParser.Parse(BuildMinimalSfnt(BuildSimpleRectGlyf(100, 0, 220, 700)));

        // Act
        RasterizedGlyph regular = TrueTypeGlyphRasterizer.Rasterize(font, 1, 20f, synthBold: false, edging: FontEdging.SubpixelAntialias);
        RasterizedGlyph bold = TrueTypeGlyphRasterizer.Rasterize(font, 1, 20f, synthBold: true, edging: FontEdging.SubpixelAntialias);

        // Assert
        long regSum = SumBytes(regular.SubpixelRgbMask!);
        long boldSum = SumBytes(bold.SubpixelRgbMask!);
        Assert.IsTrue(boldSum > regSum, $"Expected subpixel bold energy {boldSum} > regular {regSum}.");
    }

    /// <summary>驗證 TrueType 解碼保留水平筆劃並使垂直筆劃網格對齊能將分數 Y 橫槓對齊至整數像素列。</summary>
    [TestMethod]
    public void Given_FractionalHorizontalBarGlyph_When_DecodedAndGridFitted_Then_SnapsVerticalEdgesToIntegerRows()
    {
        // Arrange
        // At fontSize=16px, upm=1000: y=596 -> -9.536px, y=654 -> -10.464px (thickness ~0.928px)
        ParsedFont font = TrueTypeFontParser.Parse(BuildMinimalSfnt(BuildSimpleRectGlyf(100, 596, 800, 654)));

        // Act
        DecodedGlyphOutline outline = TrueTypeGlyphOutlineDecoder.Decode(font, 1, 16f);
        List<GlyphEdge> fitted = GlyphClarityAndGamma.ApplyVerticalStemGridFitting(outline.Edges, 16f, outline.HorizontalStems);

        // Assert
        Assert.IsNotNull(outline.HorizontalStems);
        Assert.IsTrue(outline.HorizontalStems.Count >= 2);
        Assert.AreEqual(MathF.Round(fitted[0].Y0), fitted[0].Y0, 0.001f);
        Assert.AreEqual(MathF.Round(fitted[0].Y1), fitted[0].Y1, 0.001f);
    }

    /// <summary>驗證 TrueType 複合字形使用點位對齊 (CompArgsAreXyValues=0) 時可正確平移子元件。</summary>
    [TestMethod]
    public void Given_CompositeGlyphWithPointMatching_When_Decoded_Then_AlignsChildPointToParentPoint()
    {
        // Arrange
        // gid 1: rect (100, 0)-(200, 100), point 0 is (100,0), point 2 is (200,100)
        // gid 2: composite referencing gid 1 at (0,0), then gid 1 matching parent pt 2 (200,100) to child pt 0 (100,0) => shift (+100,+100)
        byte[] g1 = BuildSimpleRectGlyf(100, 0, 200, 100);
        byte[] g2 = BuildCompositePointMatchGlyph(1, 2, 0);
        ParsedFont font = TrueTypeFontParser.Parse(BuildMinimalSfntMulti([[], g1, g2]));

        // Act
        var path = TrueTypeGlyphOutlineDecoder.DecodeToVectorPath(font, 2, 1000f, 0f, 0f);
        RectF bounds = path.ComputeBounds();

        // Assert
        Assert.AreEqual(100f, bounds.Left, 0.5f);
        Assert.AreEqual(300f, bounds.Right, 0.5f);
        Assert.AreEqual(-200f, bounds.Top, 0.5f);
        Assert.AreEqual(0f, bounds.Bottom, 0.5f);
    }

    /// <summary>驗證 CFF 解碼器支援 BCD 浮點數與自訂 FontMatrix (op 1207) 並正確套用縮放比例。</summary>
    [TestMethod]
    public void Given_CffFontWithCustomFontMatrix_When_Decoded_Then_ScalesByBcdFontMatrix()
    {
        // Arrange
        ParsedFont fontDefault = TrueTypeFontParser.Parse(BuildMinimalCffFont(useDoubleScaleMatrix: false));
        ParsedFont fontScaled = TrueTypeFontParser.Parse(BuildMinimalCffFont(useDoubleScaleMatrix: true));

        // Act
        RectF bDefault = CffGlyphOutlineDecoder.DecodeToVectorPath(fontDefault, 1, 100f).ComputeBounds();
        RectF bScaled = CffGlyphOutlineDecoder.DecodeToVectorPath(fontScaled, 1, 100f).ComputeBounds();

        // Assert
        Assert.IsTrue(bScaled.Width > bDefault.Width * 1.9f, $"Expected ~2x width: default={bDefault.Width}, scaled={bScaled.Width}");
    }

    /// <summary>驗證 TrueTypeFontSubsetter.CreateSubsetWithGlyphOrder 在缺少 GID 0 時會重新映射 CodePointToNewGid。</summary>
    [TestMethod]
    public void Given_OrderedOldGidsWithoutZero_When_CreateSubsetWithGlyphOrder_Then_RemapsCmapProperly()
    {
        // Arrange
        byte[] ttf = BuildMinimalSfnt(BuildSimpleRectGlyf(100, 100, 500, 600));
        ParsedFont font = TrueTypeFontParser.Parse(ttf);
        ushort[] order = [1]; // missing GID 0 -> subsetter prepends 0, moving old gid 1 to new gid 1
        var callerMap = new Dictionary<int, ushort> { ['A'] = 0 }; // caller's index into `order`

        // Act
        TrueTypeSubsetResult subset = TrueTypeFontSubsetter.CreateSubsetWithGlyphOrder(font, order, callerMap);
        ParsedFont reparsed = TrueTypeFontParser.Parse(subset.FontBytes);

        // Assert
        Assert.AreEqual((ushort)1, subset.CodePointToNewGid['A']);
        Assert.AreEqual((ushort)1, reparsed.GetGlyphId('A'));
    }

    /// <summary>驗證 TrueTypeFontSubsetter 在 BMP 區段超過 Format 4 的 64KB 上限時會自動退回 Format 12。</summary>
    [TestMethod]
    public void Given_MoreThan8192DisjointBmpCodePoints_When_CreateSubset_Then_FallsBackToFormat12Cleanly()
    {
        // Arrange
        ParsedFont font = TrueTypeFontParser.Parse(BuildMinimalSfnt(BuildSimpleRectGlyf(100, 100, 500, 600)));
        var manyCps = new List<int>(8200);
        for (int i = 0; i < 8200; i++)
        {
            manyCps.Add(0x0100 + (i * 2));
        }
        var map = new Dictionary<int, ushort>(8200);
        foreach (int cp in manyCps) map[cp] = 1;

        // Act
        TrueTypeSubsetResult subset = TrueTypeFontSubsetter.CreateSubsetWithGlyphOrder(font, [0, 1], map);
        ParsedFont reparsed = TrueTypeFontParser.Parse(subset.FontBytes);

        // Assert
        Assert.AreEqual((ushort)1, reparsed.GetGlyphId(manyCps[^1]));
    }

    /// <summary>驗證 ColorFontRenderer COLR v0 調色盤透明黑不會被前景取代，且 0xFFFF 仍使用前景色。</summary>
    [TestMethod]
    public void Given_ColrV0WithTransparentBlackAndForeground_When_TryGetColrLayers_Then_DistinguishesSentinel()
    {
        // Arrange
        ParsedFont font = BuildColrV0TestFont();

        // Act
        bool found = ColorFontRenderer.TryGetColrLayers(font, 1, out var layers);

        // Assert
        Assert.IsTrue(found);
        Assert.AreEqual(2, layers.Count);
        Assert.IsFalse(layers[0].UseForeground);
        Assert.AreEqual(Color.Rgba(0, 0, 0, 0), layers[0].LayerColor);
        Assert.IsTrue(layers[1].UseForeground);
    }

    /// <summary>驗證 ColorFontRenderer 可解碼 CBDT/CBLC indexFormat 2 與 3 的內嵌 PNG 圖示。</summary>
    [TestMethod]
    public void Given_CbdtCblcIndexFormat2And3_When_TryGetBitmapEmoji_Then_DecodesEmbeddedPng()
    {
        // Arrange
        byte[] png = EncodeTinyRedPng();
        ParsedFont fontFmt2 = BuildCbdtFont(indexFormat: 2, png);
        ParsedFont fontFmt3 = BuildCbdtFont(indexFormat: 3, png);

        // Act
        bool ok2 = ColorFontRenderer.TryGetBitmapEmoji(fontFmt2, 1, 16f, out RgbaImage? img2);
        bool ok3 = ColorFontRenderer.TryGetBitmapEmoji(fontFmt3, 1, 16f, out RgbaImage? img3);

        // Assert
        Assert.IsTrue(ok2 && img2 is not null && img2.Width == 2);
        Assert.IsTrue(ok3 && img3 is not null && img3.Width == 2);
    }

    /// <summary>驗證 COLR v1 PaintComposite Xor 與 PaintSweepGradient 可正確渲染與混合。</summary>
    [TestMethod]
    public void Given_ColrV1CompositeXorAndSweepGradient_When_TryDrawColorGlyph_Then_RendersExpectedPixels()
    {
        // Arrange
        ParsedFont fontXor = BuildColrV1CompositeFont(compositeMode: 11); // Xor
        ParsedFont fontOver = BuildColrV1CompositeFont(compositeMode: 3); // SrcOver
        byte[] bufXor = new byte[64 * 64 * 4];
        byte[] bufOver = new byte[64 * 64 * 4];
        var clip = new RectF(0f, 0f, 64f, 64f);

        // Act
        bool okXor = ColorFontRenderer.TryDrawColorGlyph(bufXor, 64, 64, fontXor, 1, 64f, 0f, 64f, Color.Black, clip);
        bool okOver = ColorFontRenderer.TryDrawColorGlyph(bufOver, 64, 64, fontOver, 1, 64f, 0f, 64f, Color.Black, clip);

        // Assert
        Assert.IsTrue(okXor && okOver);
        // Center of overlapping shapes is transparent under Xor, opaque under SrcOver.
        int centerIdx = ((32 * 64) + 32) * 4;
        Assert.AreEqual((byte)0, bufXor[centerIdx + 3]);
        Assert.IsTrue(bufOver[centerIdx + 3] > 200);
    }

    /// <summary>驗證 COLR v1 PaintSweepGradient 與 VarColorLine (8-byte stop stride) 可正確渲染彩色像素。</summary>
    [TestMethod]
    public void Given_ColrV1SweepGradientWithVarColorLine_When_TryDrawColorGlyph_Then_DrawsColoredPixels()
    {
        // Arrange
        ParsedFont font = BuildColrV1SweepFont();
        byte[] buffer = new byte[64 * 64 * 4];
        var clip = new RectF(0f, 0f, 64f, 64f);

        // Act
        bool drawn = ColorFontRenderer.TryDrawColorGlyph(buffer, 64, 64, font, 1, 64f, 0f, 64f, Color.Black, clip);

        // Assert
        Assert.IsTrue(drawn);
        Assert.IsTrue(HasColorChannelDominance(buffer, channel: 0) && HasColorChannelDominance(buffer, channel: 2));
    }

    /// <summary>驗證 OpenType SVG 多字形文件可隔離目標 glyph2 元素而不疊繪 glyph1。</summary>
    [TestMethod]
    public void Given_MultiGlyphOpenTypeSvg_When_DrawingGlyph2_Then_IsolatesGlyph2Only()
    {
        // Arrange
        string svg = "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 100 100'>" +
                     "<g id='glyph1'><rect x='0' y='0' width='100' height='100' fill='#ff0000'/></g>" +
                     "<g id='glyph2'><rect x='0' y='0' width='100' height='100' fill='#0000ff'/></g></svg>";
        ParsedFont font = BuildOpenTypeSvgFont(startGid: 1, endGid: 2, svg);
        byte[] buffer = new byte[64 * 64 * 4];

        // Act
        bool drawn = ColorFontRenderer.TryDrawColorGlyph(buffer, 64, 64, font, 2, 48f, 8f, 52f, Color.Black, new RectF(0f, 0f, 64f, 64f));

        // Assert
        Assert.IsTrue(drawn);
        Assert.IsFalse(HasColorChannelDominance(buffer, channel: 0), "glyph1 red layer must not be drawn for glyph2.");
        Assert.IsTrue(HasColorChannelDominance(buffer, channel: 2), "glyph2 blue layer should be drawn.");
    }

    /// <summary>驗證畸形 cmap Format 12 (numGroups=0x80000001) 在 TryParse 時應安全回傳 false。</summary>
    [TestMethod]
    public void Given_MalformedCmapFormat12NumGroupsOverflow_When_TryParse_Then_ReturnsFalseSafely()
    {
        // Arrange
        var tables = new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["head"] = BuildHeadTable(indexToLocFormat: 1),
            ["hhea"] = BuildHheaTable(1),
            ["maxp"] = BuildMaxpTable(2),
            ["hmtx"] = BuildHmtxTable(2, 600),
            ["cmap"] = BuildBadCmapFormat12(),
            ["loca"] = new byte[12],
            ["glyf"] = [0, 0, 0, 0]
        };
        byte[] sfnt = AssembleSfnt(tables);

        // Act
        bool ok = TrueTypeFontParser.TryParse(sfnt, 0, out ParsedFont? parsed);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsNull(parsed);
    }

    private static bool HasColorChannelDominance(byte[] buffer, int channel)
    {
        for (int i = 0; i + 3 < buffer.Length; i += 4)
        {
            if (buffer[i + 3] < 20) continue;
            int other1 = (channel + 1) % 3;
            int other2 = (channel + 2) % 3;
            if (buffer[i + channel] > 180 && buffer[i + other1] < 80 && buffer[i + other2] < 80)
                return true;
        }
        return false;
    }

    private static long SumBytes(byte[] data)
    {
        long sum = 0;
        for (int i = 0; i < data.Length; i++) sum += data[i];
        return sum;
    }

    private static uint ComputeWholeChecksum(ReadOnlySpan<byte> data)
    {
        uint sum = 0;
        int i = 0;
        while (i + 4 <= data.Length)
        {
            sum = unchecked(sum + BinaryPrimitives.ReadUInt32BigEndian(data.Slice(i, 4)));
            i += 4;
        }
        if (i < data.Length)
        {
            uint tail = 0;
            for (int b = 0; i + b < data.Length; b++) tail |= (uint)data[i + b] << (24 - (b * 8));
            sum = unchecked(sum + tail);
        }
        return sum;
    }

    private static byte[] BuildBadCmapFormat12()
    {
        byte[] cmap = new byte[4 + 8 + 16];
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(2, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(4, 2), 3);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(6, 2), 10);
        BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(8, 4), 12);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(12, 2), 12);
        BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(24, 4), 0x80000001u);
        return cmap;
    }

    private static byte[] BuildWoff2WithTransformedGlyfAndHmtx()
    {
        byte[] head = BuildHeadTable(indexToLocFormat: 0);
        byte[] hhea = BuildHheaTable(1);
        byte[] maxp = BuildMaxpTable(2);
        byte[] cmap = BuildCmapFormat4('A', 1);

        // Transformed hmtx (flags=0x03: omit both proportional and monospace LSBs)
        byte[] txHmtx = new byte[3];
        txHmtx[0] = 0x03;
        BinaryPrimitives.WriteUInt16BigEndian(txHmtx.AsSpan(1, 2), 600);

        // Transformed glyf with gid 0 empty, gid 1 triangle starting at xMin=120
        byte[] nContours = [0, 0, 0, 1];
        byte[] nPoints = [3];
        byte[] flags = [127, 125, 126];
        using var glMs = new MemoryStream();
        byte[] u2 = new byte[2];
        void W16(ushort v) { BinaryPrimitives.WriteUInt16BigEndian(u2, v); glMs.Write(u2); }
        W16(120); W16(100);
        W16(400); W16(0);
        W16(200); W16(500);
        glMs.WriteByte(0);
        byte[] glyphS = glMs.ToArray();
        byte[] bboxS = new byte[4];

        byte[] txGlyf = new byte[36 + nContours.Length + nPoints.Length + flags.Length + glyphS.Length + bboxS.Length];
        BinaryPrimitives.WriteUInt16BigEndian(txGlyf.AsSpan(4, 2), 2);
        BinaryPrimitives.WriteUInt16BigEndian(txGlyf.AsSpan(6, 2), 0);
        BinaryPrimitives.WriteUInt32BigEndian(txGlyf.AsSpan(8, 4), (uint)nContours.Length);
        BinaryPrimitives.WriteUInt32BigEndian(txGlyf.AsSpan(12, 4), (uint)nPoints.Length);
        BinaryPrimitives.WriteUInt32BigEndian(txGlyf.AsSpan(16, 4), (uint)flags.Length);
        BinaryPrimitives.WriteUInt32BigEndian(txGlyf.AsSpan(20, 4), (uint)glyphS.Length);
        BinaryPrimitives.WriteUInt32BigEndian(txGlyf.AsSpan(28, 4), (uint)bboxS.Length);
        int off = 36;
        nContours.CopyTo(txGlyf.AsSpan(off)); off += nContours.Length;
        nPoints.CopyTo(txGlyf.AsSpan(off)); off += nPoints.Length;
        flags.CopyTo(txGlyf.AsSpan(off)); off += flags.Length;
        glyphS.CopyTo(txGlyf.AsSpan(off)); off += glyphS.Length;
        bboxS.CopyTo(txGlyf.AsSpan(off));

        using var rawStream = new MemoryStream();
        rawStream.Write(cmap);
        rawStream.Write(head);
        rawStream.Write(hhea);
        rawStream.Write(txHmtx);
        rawStream.Write(maxp);
        rawStream.Write(txGlyf);
        byte[] rawBytes = rawStream.ToArray();

        using var brotliMs = new MemoryStream();
        using (var br = new BrotliStream(brotliMs, CompressionLevel.Fastest, leaveOpen: true)) br.Write(rawBytes);
        byte[] compressed = brotliMs.ToArray();

        using var dir = new MemoryStream();
        void AddEntry(int knownIdx, int transformBits, int origLen, int? txLen = null)
        {
            dir.WriteByte((byte)((transformBits << 6) | (knownIdx & 0x3F)));
            WriteBase128(dir, (uint)origLen);
            if (txLen.HasValue) WriteBase128(dir, (uint)txLen.Value);
        }
        AddEntry(0, 0, cmap.Length);
        AddEntry(1, 0, head.Length);
        AddEntry(2, 0, hhea.Length);
        AddEntry(3, 1, 6, txHmtx.Length); // hmtx transform=1
        AddEntry(4, 0, maxp.Length);
        AddEntry(10, 0, txGlyf.Length + 32, txGlyf.Length);
        AddEntry(11, 0, 6, 0);

        byte[] dirBytes = dir.ToArray();
        byte[] woff2 = new byte[48 + dirBytes.Length + compressed.Length];
        "wOF2"u8.CopyTo(woff2.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32BigEndian(woff2.AsSpan(4, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt32BigEndian(woff2.AsSpan(8, 4), (uint)woff2.Length);
        BinaryPrimitives.WriteUInt16BigEndian(woff2.AsSpan(12, 2), 7);
        BinaryPrimitives.WriteUInt32BigEndian(woff2.AsSpan(16, 4), 2048);
        BinaryPrimitives.WriteUInt32BigEndian(woff2.AsSpan(20, 4), (uint)compressed.Length);
        dirBytes.CopyTo(woff2.AsSpan(48));
        compressed.CopyTo(woff2.AsSpan(48 + dirBytes.Length));
        return woff2;
    }

    private static void WriteBase128(MemoryStream ms, uint v)
    {
        if (v < 0x80) { ms.WriteByte((byte)v); return; }
        Span<byte> buf = stackalloc byte[5];
        int n = 0;
        buf[n++] = (byte)(v & 0x7F);
        v >>= 7;
        while (v > 0) { buf[n++] = (byte)((v & 0x7F) | 0x80); v >>= 7; }
        for (int i = n - 1; i >= 0; i--) ms.WriteByte(buf[i]);
    }

    private static ParsedFont BuildColrV0TestFont()
    {
        byte[] g1 = BuildSimpleRectGlyf(100, 100, 500, 500);
        byte[] cpal = new byte[16];
        BinaryPrimitives.WriteUInt16BigEndian(cpal.AsSpan(2, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(cpal.AsSpan(4, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(cpal.AsSpan(6, 2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(cpal.AsSpan(8, 4), 12);
        // color[0] = transparent black (0,0,0,0)

        byte[] colr = new byte[14 + 6 + 8];
        BinaryPrimitives.WriteUInt16BigEndian(colr.AsSpan(0, 2), 0); // v0
        BinaryPrimitives.WriteUInt16BigEndian(colr.AsSpan(2, 2), 1); // numBaseGlyphRecords
        BinaryPrimitives.WriteUInt32BigEndian(colr.AsSpan(4, 4), 14);
        BinaryPrimitives.WriteUInt32BigEndian(colr.AsSpan(8, 4), 20);
        BinaryPrimitives.WriteUInt16BigEndian(colr.AsSpan(12, 2), 2); // numLayerRecords
        BinaryPrimitives.WriteUInt16BigEndian(colr.AsSpan(14, 2), 1); // gid 1
        BinaryPrimitives.WriteUInt16BigEndian(colr.AsSpan(16, 2), 0); // firstLayer
        BinaryPrimitives.WriteUInt16BigEndian(colr.AsSpan(18, 2), 2); // count
        BinaryPrimitives.WriteUInt16BigEndian(colr.AsSpan(20, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(colr.AsSpan(22, 2), 0); // palette[0] transparent black
        BinaryPrimitives.WriteUInt16BigEndian(colr.AsSpan(24, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(colr.AsSpan(26, 2), 0xFFFF); // foreground sentinel

        byte[] sfnt = BuildMinimalSfnt(g1, new Dictionary<string, byte[]> { ["COLR"] = colr, ["CPAL"] = cpal });
        return TrueTypeFontParser.Parse(sfnt);
    }

    private static ParsedFont BuildCbdtFont(ushort indexFormat, byte[] png)
    {
        byte[] g1 = BuildSimpleRectGlyf(100, 100, 500, 500);
        byte[] cbdt = new byte[4 + 4 + png.Length];
        BinaryPrimitives.WriteUInt32BigEndian(cbdt.AsSpan(0, 4), 0x00030000u);
        BinaryPrimitives.WriteUInt32BigEndian(cbdt.AsSpan(4, 4), (uint)png.Length);
        png.CopyTo(cbdt.AsSpan(8));

        byte[] subTable;
        if (indexFormat == 2)
        {
            subTable = new byte[20];
            BinaryPrimitives.WriteUInt16BigEndian(subTable.AsSpan(0, 2), 2);
            BinaryPrimitives.WriteUInt16BigEndian(subTable.AsSpan(2, 2), 19); // PNG only
            BinaryPrimitives.WriteUInt32BigEndian(subTable.AsSpan(4, 4), 4);  // imageDataOffset
            BinaryPrimitives.WriteUInt32BigEndian(subTable.AsSpan(8, 4), (uint)(4 + png.Length)); // imageSize
        }
        else
        {
            subTable = new byte[12];
            BinaryPrimitives.WriteUInt16BigEndian(subTable.AsSpan(0, 2), 3);
            BinaryPrimitives.WriteUInt16BigEndian(subTable.AsSpan(2, 2), 19);
            BinaryPrimitives.WriteUInt32BigEndian(subTable.AsSpan(4, 4), 4);
            BinaryPrimitives.WriteUInt16BigEndian(subTable.AsSpan(8, 2), 0);
            BinaryPrimitives.WriteUInt16BigEndian(subTable.AsSpan(10, 2), (ushort)(4 + png.Length));
        }

        int idxArrOff = 8 + 48;
        byte[] cblc = new byte[idxArrOff + 8 + subTable.Length];
        BinaryPrimitives.WriteUInt32BigEndian(cblc.AsSpan(0, 4), 0x00030000u);
        BinaryPrimitives.WriteUInt32BigEndian(cblc.AsSpan(4, 4), 1); // numSizes
        BinaryPrimitives.WriteUInt32BigEndian(cblc.AsSpan(8, 4), (uint)idxArrOff);
        BinaryPrimitives.WriteUInt32BigEndian(cblc.AsSpan(16, 4), 1); // numSubTables
        cblc[8 + 45] = 16; // ppemY
        BinaryPrimitives.WriteUInt16BigEndian(cblc.AsSpan(idxArrOff, 2), 1); // firstGid
        BinaryPrimitives.WriteUInt16BigEndian(cblc.AsSpan(idxArrOff + 2, 2), 1); // lastGid
        BinaryPrimitives.WriteUInt32BigEndian(cblc.AsSpan(idxArrOff + 4, 4), 8); // addOff
        subTable.CopyTo(cblc.AsSpan(idxArrOff + 8));

        return TrueTypeFontParser.Parse(BuildMinimalSfnt(g1, new Dictionary<string, byte[]> { ["CBLC"] = cblc, ["CBDT"] = cbdt }));
    }

    private static ParsedFont BuildColrV1CompositeFont(byte compositeMode)
    {
        byte[] g1 = BuildSimpleRectGlyf(100, 100, 900, 900);
        byte[] cpal = new byte[12 + 8];
        BinaryPrimitives.WriteUInt16BigEndian(cpal.AsSpan(2, 2), 2);
        BinaryPrimitives.WriteUInt16BigEndian(cpal.AsSpan(4, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(cpal.AsSpan(6, 2), 2);
        BinaryPrimitives.WriteUInt32BigEndian(cpal.AsSpan(8, 4), 12);
        cpal[12] = 0; cpal[13] = 0; cpal[14] = 255; cpal[15] = 255; // red BGRA
        cpal[16] = 255; cpal[17] = 0; cpal[18] = 0; cpal[19] = 255; // blue BGRA

        // COLR v1 header(34) + BaseGlyphList(10) = 44
        // PaintComposite(8) at 44 -> src=PaintGlyph(6) at 52 -> PaintSolid(5) at 58; dst=PaintGlyph(6) at 63 -> PaintSolid(5) at 69
        byte[] colr = new byte[74];
        BinaryPrimitives.WriteUInt16BigEndian(colr.AsSpan(0, 2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(colr.AsSpan(14, 4), 34);
        BinaryPrimitives.WriteUInt32BigEndian(colr.AsSpan(34, 4), 1);
        BinaryPrimitives.WriteUInt16BigEndian(colr.AsSpan(38, 2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(colr.AsSpan(40, 4), 10);

        colr[44] = 32; // PaintComposite
        WriteOffset24(colr.AsSpan(45, 3), 8); // src at 52
        colr[48] = compositeMode;
        WriteOffset24(colr.AsSpan(49, 3), 19); // dst at 63

        colr[52] = 10; // src PaintGlyph
        WriteOffset24(colr.AsSpan(53, 3), 6); // PaintSolid at 58
        BinaryPrimitives.WriteUInt16BigEndian(colr.AsSpan(56, 2), 1);
        colr[58] = 2;
        BinaryPrimitives.WriteUInt16BigEndian(colr.AsSpan(59, 2), 1); // blue
        BinaryPrimitives.WriteInt16BigEndian(colr.AsSpan(61, 2), 0x4000);

        colr[63] = 10; // dst PaintGlyph
        WriteOffset24(colr.AsSpan(64, 3), 6); // PaintSolid at 69
        BinaryPrimitives.WriteUInt16BigEndian(colr.AsSpan(67, 2), 1);
        colr[69] = 2;
        BinaryPrimitives.WriteUInt16BigEndian(colr.AsSpan(70, 2), 0); // red
        BinaryPrimitives.WriteInt16BigEndian(colr.AsSpan(72, 2), 0x4000);

        return TrueTypeFontParser.Parse(BuildMinimalSfnt(g1, new Dictionary<string, byte[]> { ["COLR"] = colr, ["CPAL"] = cpal }));
    }

    private static ParsedFont BuildColrV1SweepFont()
    {
        byte[] g1 = BuildSimpleRectGlyf(0, 0, 1000, 1000);
        byte[] cpal = new byte[12 + 8];
        BinaryPrimitives.WriteUInt16BigEndian(cpal.AsSpan(2, 2), 2);
        BinaryPrimitives.WriteUInt16BigEndian(cpal.AsSpan(4, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(cpal.AsSpan(6, 2), 2);
        BinaryPrimitives.WriteUInt32BigEndian(cpal.AsSpan(8, 4), 12);
        cpal[12] = 0; cpal[13] = 0; cpal[14] = 255; cpal[15] = 255; // red BGRA
        cpal[16] = 255; cpal[17] = 0; cpal[18] = 0; cpal[19] = 255; // blue BGRA

        // header(34) + BaseGlyphList(10) + PaintGlyph(6) + PaintVarSweepGradient(16) + VarColorLine(3 + 2*8 = 19) = 85
        byte[] colr = new byte[85];
        BinaryPrimitives.WriteUInt16BigEndian(colr.AsSpan(0, 2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(colr.AsSpan(14, 4), 34);
        BinaryPrimitives.WriteUInt32BigEndian(colr.AsSpan(34, 4), 1);
        BinaryPrimitives.WriteUInt16BigEndian(colr.AsSpan(38, 2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(colr.AsSpan(40, 4), 10);

        colr[44] = 10; // PaintGlyph
        WriteOffset24(colr.AsSpan(45, 3), 6); // sweep at 50
        BinaryPrimitives.WriteUInt16BigEndian(colr.AsSpan(48, 2), 1);

        colr[50] = 9; // PaintVarSweepGradient
        WriteOffset24(colr.AsSpan(51, 3), 16); // VarColorLine at 66
        BinaryPrimitives.WriteInt16BigEndian(colr.AsSpan(54, 2), 500);
        BinaryPrimitives.WriteInt16BigEndian(colr.AsSpan(56, 2), 500);
        BinaryPrimitives.WriteInt16BigEndian(colr.AsSpan(58, 2), 0);      // 0 deg
        BinaryPrimitives.WriteInt16BigEndian(colr.AsSpan(60, 2), 0x4000); // 180 deg

        colr[66] = 0; // Clamp
        BinaryPrimitives.WriteUInt16BigEndian(colr.AsSpan(67, 2), 2); // 2 VarColorStops (8 bytes each!)
        // Stop 0: pos=0, pal=0 (red), alpha=1, varIdx=0
        BinaryPrimitives.WriteInt16BigEndian(colr.AsSpan(69, 2), 0);
        BinaryPrimitives.WriteUInt16BigEndian(colr.AsSpan(71, 2), 0);
        BinaryPrimitives.WriteInt16BigEndian(colr.AsSpan(73, 2), 0x4000);
        // Stop 1 (starts at 77): pos=1, pal=1 (blue), alpha=1, varIdx=0
        BinaryPrimitives.WriteInt16BigEndian(colr.AsSpan(77, 2), 0x4000);
        BinaryPrimitives.WriteUInt16BigEndian(colr.AsSpan(79, 2), 1);
        BinaryPrimitives.WriteInt16BigEndian(colr.AsSpan(81, 2), 0x4000);

        return TrueTypeFontParser.Parse(BuildMinimalSfnt(g1, new Dictionary<string, byte[]> { ["COLR"] = colr, ["CPAL"] = cpal }));
    }

    private static ParsedFont BuildOpenTypeSvgFont(ushort startGid, ushort endGid, string xml)
    {
        byte[] g = BuildSimpleRectGlyf(100, 100, 500, 500);
        byte[] payload = Encoding.UTF8.GetBytes(xml);
        byte[] svg = new byte[10 + 14 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(svg.AsSpan(2, 4), 10);
        BinaryPrimitives.WriteUInt16BigEndian(svg.AsSpan(10, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(svg.AsSpan(12, 2), startGid);
        BinaryPrimitives.WriteUInt16BigEndian(svg.AsSpan(14, 2), endGid);
        BinaryPrimitives.WriteUInt32BigEndian(svg.AsSpan(16, 4), 14);
        BinaryPrimitives.WriteUInt32BigEndian(svg.AsSpan(20, 4), (uint)payload.Length);
        payload.CopyTo(svg.AsSpan(24));
        return TrueTypeFontParser.Parse(BuildMinimalSfntMulti([[], g, g], new Dictionary<string, byte[]> { ["SVG "] = svg }));
    }

    private static void WriteOffset24(Span<byte> dst, int value)
    {
        dst[0] = (byte)(value >> 16);
        dst[1] = (byte)(value >> 8);
        dst[2] = (byte)value;
    }

    private static byte[] EncodeTinyRedPng()
    {
        byte[] rgba = new byte[2 * 2 * 4];
        for (int i = 0; i < rgba.Length; i += 4) { rgba[i] = 255; rgba[i + 3] = 255; }
        return PngCodec.Encode(rgba, 2, 2);
    }

    private static byte[] BuildMinimalCffFont(bool useDoubleScaleMatrix)
    {
        // Build CharString for glyph 1: rect (0,0)-(500,500)
        byte[] cs0 = [14]; // endchar
        byte[] cs1 =
        [
            0xF7, 0x00, // 108? use short int 28
            28, 0, 0,   // rmoveto (0,0)
            28, 0, 0,
            21,         // rmoveto
            28, 1, 0xF4, 28, 0, 0, 5, // rlineto (500, 0)
            28, 0, 0, 28, 1, 0xF4, 5, // rlineto (0, 500)
            28, 0xFE, 0x0C, 28, 0, 0, 5, // rlineto (-500, 0)
            14          // endchar
        ];
        // Clean up leading dummy bytes on cs1
        cs1 = cs1[2..];

        byte[] BuildIndex(params byte[][] items)
        {
            using var ms = new MemoryStream();
            Span<byte> u2 = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(u2, (ushort)items.Length);
            ms.Write(u2);
            if (items.Length == 0) return ms.ToArray();
            ms.WriteByte(2); // offSize = 2
            ushort cur = 1;
            BinaryPrimitives.WriteUInt16BigEndian(u2, cur); ms.Write(u2);
            foreach (byte[] it in items)
            {
                cur += (ushort)it.Length;
                BinaryPrimitives.WriteUInt16BigEndian(u2, cur); ms.Write(u2);
            }
            foreach (byte[] it in items) ms.Write(it);
            return ms.ToArray();
        }

        byte[] header = [1, 0, 4, 2];
        byte[] nameIdx = BuildIndex("Test"u8.ToArray());
        byte[] stringIdx = BuildIndex();
        byte[] gsubrIdx = BuildIndex();

        // Build Top DICT with placeholder charStrings offset (fixed length via 29 int32)
        using var dictMs = new MemoryStream();
        if (useDoubleScaleMatrix)
        {
            // BCD 0.002 = 0x0A, 0x00, 0x2F
            byte[] bcd002 = [30, 0x0A, 0x00, 0x2F];
            dictMs.Write(bcd002); dictMs.WriteByte(139);
            dictMs.WriteByte(139); dictMs.Write(bcd002);
            dictMs.WriteByte(139); dictMs.WriteByte(139);
            dictMs.WriteByte(12); dictMs.WriteByte(7); // FontMatrix op 12 7
        }
        int csOffPos = (int)dictMs.Position + 1;
        dictMs.Write([29, 0, 0, 0, 0, 17]); // charStrings offset op 17
        byte[] topDictBody = dictMs.ToArray();
        byte[] topDictIdx = BuildIndex(topDictBody);

        int csOffset = header.Length + nameIdx.Length + topDictIdx.Length + stringIdx.Length + gsubrIdx.Length;
        BinaryPrimitives.WriteInt32BigEndian(topDictBody.AsSpan(csOffPos, 4), csOffset);
        topDictIdx = BuildIndex(topDictBody);

        byte[] csIdx = BuildIndex(cs0, cs1);
        byte[] cff = [.. header, .. nameIdx, .. topDictIdx, .. stringIdx, .. gsubrIdx, .. csIdx];

        var tables = new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["CFF "] = cff,
            ["cmap"] = BuildCmapFormat4('A', 1),
            ["head"] = BuildHeadTable(indexToLocFormat: 0),
            ["hhea"] = BuildHheaTable(2),
            ["hmtx"] = BuildHmtxTable(2, 600),
            ["maxp"] = BuildMaxpTable(2)
        };
        return AssembleSfnt(tables, 0x4F54544Fu);
    }

    private static byte[] BuildCompositePointMatchGlyph(ushort subGid, ushort parentPt, ushort childPt)
    {
        using var ms = new MemoryStream();
        byte[] b2 = new byte[2];
        void W16(short v) { BinaryPrimitives.WriteInt16BigEndian(b2, v); ms.Write(b2); }
        void U16(ushort v) { BinaryPrimitives.WriteUInt16BigEndian(b2, v); ms.Write(b2); }
        W16(-1); W16(100); W16(0); W16(300); W16(200);
        // Component 0: XY=(0,0), MORE_COMPONENTS=0x20, ARGS_ARE_XY=0x02
        U16(0x0022); U16(subGid); ms.WriteByte(0); ms.WriteByte(0);
        // Component 1: point match (ARGS_ARE_XY=0), parentPt, childPt
        U16(0x0000); U16(subGid); ms.WriteByte((byte)parentPt); ms.WriteByte((byte)childPt);
        while ((ms.Position & 3) != 0) ms.WriteByte(0);
        return ms.ToArray();
    }

    private static byte[] BuildSimpleRectGlyf(short x0, short y0, short x1, short y1)
    {
        using var ms = new MemoryStream();
        byte[] b2 = new byte[2];
        void W16(short v) { BinaryPrimitives.WriteInt16BigEndian(b2, v); ms.Write(b2); }
        W16(1); W16(x0); W16(y0); W16(x1); W16(y1);
        W16(3); // endPts[0]
        W16(0); // instrLen
        ms.WriteByte(1); ms.WriteByte(1); ms.WriteByte(1); ms.WriteByte(1);
        W16(x0); W16((short)(x1 - x0)); W16(0); W16((short)(x0 - x1));
        W16(y0); W16(0); W16((short)(y1 - y0)); W16(0);
        while ((ms.Position & 3) != 0) ms.WriteByte(0);
        return ms.ToArray();
    }

    private static byte[] BuildMinimalSfnt(byte[] glyph1, Dictionary<string, byte[]>? extraTables = null)
        => BuildMinimalSfntMulti([[], glyph1], extraTables);

    private static byte[] BuildMinimalSfntMulti(byte[][] glyphs, Dictionary<string, byte[]>? extraTables = null)
    {
        using var glyfMs = new MemoryStream();
        byte[] loca = new byte[(glyphs.Length + 1) * 4];
        for (int i = 0; i < glyphs.Length; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(loca.AsSpan(i * 4, 4), (uint)glyfMs.Position);
            glyfMs.Write(glyphs[i]);
            while ((glyfMs.Position & 3) != 0) glyfMs.WriteByte(0);
        }
        BinaryPrimitives.WriteUInt32BigEndian(loca.AsSpan(glyphs.Length * 4, 4), (uint)glyfMs.Position);
        if (glyfMs.Length == 0) glyfMs.Write([0, 0, 0, 0]);

        var tables = new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["head"] = BuildHeadTable(indexToLocFormat: 1),
            ["hhea"] = BuildHheaTable((ushort)glyphs.Length),
            ["maxp"] = BuildMaxpTable((ushort)glyphs.Length),
            ["hmtx"] = BuildHmtxTable((ushort)glyphs.Length, 600),
            ["cmap"] = BuildCmapFormat4('A', 1),
            ["loca"] = loca,
            ["glyf"] = glyfMs.ToArray()
        };
        if (extraTables is not null)
        {
            foreach (KeyValuePair<string, byte[]> kv in extraTables) tables[kv.Key] = kv.Value;
        }
        return AssembleSfnt(tables);
    }

    private static byte[] BuildHeadTable(short indexToLocFormat)
    {
        byte[] b = new byte[54];
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(0, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(18, 2), 1000);
        BinaryPrimitives.WriteInt16BigEndian(b.AsSpan(40, 2), 1000);
        BinaryPrimitives.WriteInt16BigEndian(b.AsSpan(42, 2), 1000);
        BinaryPrimitives.WriteInt16BigEndian(b.AsSpan(50, 2), indexToLocFormat);
        return b;
    }

    private static byte[] BuildHheaTable(ushort numHMetrics)
    {
        byte[] b = new byte[36];
        BinaryPrimitives.WriteInt16BigEndian(b.AsSpan(4, 2), 800);
        BinaryPrimitives.WriteInt16BigEndian(b.AsSpan(6, 2), -200);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(34, 2), numHMetrics);
        return b;
    }

    private static byte[] BuildMaxpTable(ushort numGlyphs)
    {
        byte[] b = new byte[6];
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(0, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(4, 2), numGlyphs);
        return b;
    }

    private static byte[] BuildHmtxTable(ushort numGlyphs, ushort adv)
    {
        byte[] b = new byte[numGlyphs * 4];
        for (int i = 0; i < numGlyphs; i++) BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(i * 4, 2), adv);
        return b;
    }

    private static byte[] BuildCmapFormat4(char ch, ushort gid)
    {
        byte[] b = new byte[4 + 8 + 32];
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(2, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(4, 2), 3);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(6, 2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(8, 4), 12);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(12, 2), 4);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(14, 2), 32);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(18, 2), 4);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(26, 2), ch);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(28, 2), 0xFFFF);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(32, 2), ch);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(34, 2), 0xFFFF);
        BinaryPrimitives.WriteInt16BigEndian(b.AsSpan(36, 2), (short)(gid - ch));
        BinaryPrimitives.WriteInt16BigEndian(b.AsSpan(38, 2), 1);
        return b;
    }

    private static byte[] AssembleSfnt(SortedDictionary<string, byte[]> tables, uint flavor = 0x00010000u)
    {
        int n = tables.Count;
        int dir = 12 + (n * 16);
        int total = dir;
        foreach (byte[] t in tables.Values) total += (t.Length + 3) & ~3;
        byte[] sfnt = new byte[total];
        BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(0, 4), flavor);
        BinaryPrimitives.WriteUInt16BigEndian(sfnt.AsSpan(4, 2), (ushort)n);
        int idx = 0, dataOff = dir;
        foreach ((string tag, byte[] data) in tables)
        {
            int r = 12 + (idx++ * 16);
            Encoding.ASCII.GetBytes(tag.PadRight(4)[..4]).CopyTo(sfnt.AsSpan(r, 4));
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(r + 8, 4), (uint)dataOff);
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(r + 12, 4), (uint)data.Length);
            data.CopyTo(sfnt, dataOff);
            dataOff += (data.Length + 3) & ~3;
        }
        return sfnt;
    }
}
