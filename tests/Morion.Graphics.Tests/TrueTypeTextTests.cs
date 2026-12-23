using System.Buffers.Binary;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics;
using Morion.Graphics.Drawing;
using Morion.Graphics.Surface;
using Morion.Graphics.Typography;

namespace Morion.Graphics.Tests;

[TestClass]
public sealed class MorionGraphicsTrueTypeTextTests
{
    private static byte[] BuildSyntheticOutlineSfnt(ushort primaryChar = 'O', ushort compositeChar = 'Q')
    {
        byte[] g1 = BuildHollowRoundedSquareSimpleGlyph();
        byte[] g2 = BuildCompositeScaledOffsetGlyph(sourceGid: 1, dx: 40, dy: 0, scaleF2Dot14: 0x3000); // 0.75x

        int g1Len = (g1.Length + 3) & ~3;
        int g2Len = (g2.Length + 3) & ~3;
        byte[] glyf = new byte[g1Len + g2Len];
        g1.CopyTo(glyf, 0);
        g2.CopyTo(glyf, g1Len);

        // indexToLocFormat = 1 (32-bit offsets for 4 entries: GID0=[0,0], GID1=[0,g1Len], GID2=[g1Len, g1Len+g2Len])
        byte[] loca = new byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(loca.AsSpan(4, 4), 0);
        BinaryPrimitives.WriteUInt32BigEndian(loca.AsSpan(8, 4), (uint)g1Len);
        BinaryPrimitives.WriteUInt32BigEndian(loca.AsSpan(12, 4), (uint)(g1Len + g2Len));

        var tables = new (string Tag, byte[] Data)[]
        {
            ("cmap", BuildCmapTwoChars(primaryChar, compositeChar)),
            ("glyf", glyf),
            ("head", BuildHeadTable()),
            ("hhea", BuildHheaTable()),
            ("hmtx", BuildHmtxTable()),
            ("loca", loca),
            ("maxp", BuildMaxpTable())
        };

        int headerSize = 12 + (tables.Length * 16);
        int totalSize = headerSize;
        foreach ((_, byte[] data) in tables)
        {
            totalSize += (data.Length + 3) & ~3;
        }

        byte[] sfnt = new byte[totalSize];
        BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(0, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt16BigEndian(sfnt.AsSpan(4, 2), (ushort)tables.Length);

        int dataPos = headerSize;
        for (int i = 0; i < tables.Length; i++)
        {
            int recPos = 12 + (i * 16);
            Encoding.ASCII.GetBytes(tables[i].Tag, sfnt.AsSpan(recPos, 4));
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(recPos + 8, 4), (uint)dataPos);
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(recPos + 12, 4), (uint)tables[i].Data.Length);
            tables[i].Data.CopyTo(sfnt, dataPos);
            dataPos += (tables[i].Data.Length + 3) & ~3;
        }

        return sfnt;
    }

    private static byte[] BuildHollowRoundedSquareSimpleGlyph()
    {
        // Outer CW contour (0..800 x 0..800, with diagonal quadratic top corner):
        // 0:(100,0) on, 1:(700,0) on, 2:(800,400) off, 3:(700,800) on, 4:(100,800) on
        // Inner CCW hole (250..550 x 250..550):
        // 5:(250,250) on, 6:(250,550) on, 7:(550,550) on, 8:(550,250) on
        (short X, short Y, byte Flag)[] pts =
        [
            (100, 0, 1), (700, 0, 1), (800, 400, 0), (700, 800, 1), (100, 800, 1),
            (250, 250, 1), (250, 550, 1), (550, 550, 1), (550, 250, 1)
        ];

        using var ms = new MemoryStream();
        byte[] buf = new byte[2];

        void WriteI16(short v) { BinaryPrimitives.WriteInt16BigEndian(buf, v); ms.Write(buf); }
        void WriteU16(ushort v) { BinaryPrimitives.WriteUInt16BigEndian(buf, v); ms.Write(buf); }

        WriteI16(2);    // numberOfContours
        WriteI16(100); WriteI16(0); WriteI16(800); WriteI16(800); // bbox
        WriteU16(4);    // endPtsOfContours[0]
        WriteU16(8);    // endPtsOfContours[1]
        WriteU16(0);    // instructionLength

        foreach ((_, _, byte fl) in pts) ms.WriteByte(fl);

        short prevX = 0;
        foreach ((short x, _, _) in pts) { WriteI16((short)(x - prevX)); prevX = x; }

        short prevY = 0;
        foreach ((_, short y, _) in pts) { WriteI16((short)(y - prevY)); prevY = y; }

        return ms.ToArray();
    }

    private static byte[] BuildCompositeScaledOffsetGlyph(ushort sourceGid, short dx, short dy, short scaleF2Dot14)
    {
        byte[] g = new byte[20];
        BinaryPrimitives.WriteInt16BigEndian(g.AsSpan(0, 2), -1);       // composite
        BinaryPrimitives.WriteInt16BigEndian(g.AsSpan(4, 2), 600);
        BinaryPrimitives.WriteInt16BigEndian(g.AsSpan(6, 2), 600);
        BinaryPrimitives.WriteUInt16BigEndian(g.AsSpan(10, 2), 0x000B); // ARG_WORDS | ARGS_XY | WE_HAVE_A_SCALE
        BinaryPrimitives.WriteUInt16BigEndian(g.AsSpan(12, 2), sourceGid);
        BinaryPrimitives.WriteInt16BigEndian(g.AsSpan(14, 2), dx);
        BinaryPrimitives.WriteInt16BigEndian(g.AsSpan(16, 2), dy);
        BinaryPrimitives.WriteInt16BigEndian(g.AsSpan(18, 2), scaleF2Dot14);
        return g;
    }

    private static byte[] BuildHeadTable()
    {
        byte[] head = new byte[54];
        BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(0, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt16BigEndian(head.AsSpan(18, 2), 1000);
        BinaryPrimitives.WriteInt16BigEndian(head.AsSpan(40, 2), 800);
        BinaryPrimitives.WriteInt16BigEndian(head.AsSpan(42, 2), 800);
        BinaryPrimitives.WriteInt16BigEndian(head.AsSpan(50, 2), 1); // indexToLocFormat = 1
        return head;
    }

    private static byte[] BuildHheaTable()
    {
        byte[] hhea = new byte[36];
        BinaryPrimitives.WriteUInt32BigEndian(hhea.AsSpan(0, 4), 0x00010000u);
        BinaryPrimitives.WriteInt16BigEndian(hhea.AsSpan(4, 2), 850);
        BinaryPrimitives.WriteInt16BigEndian(hhea.AsSpan(6, 2), -150);
        BinaryPrimitives.WriteUInt16BigEndian(hhea.AsSpan(34, 2), 3);
        return hhea;
    }

    private static byte[] BuildMaxpTable()
    {
        byte[] maxp = new byte[6];
        BinaryPrimitives.WriteUInt32BigEndian(maxp.AsSpan(0, 4), 0x00005000u);
        BinaryPrimitives.WriteUInt16BigEndian(maxp.AsSpan(4, 2), 3);
        return maxp;
    }

    private static byte[] BuildHmtxTable()
    {
        byte[] hmtx = new byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(hmtx.AsSpan(0, 2), 400);
        BinaryPrimitives.WriteUInt16BigEndian(hmtx.AsSpan(4, 2), 900);
        BinaryPrimitives.WriteUInt16BigEndian(hmtx.AsSpan(8, 2), 800);
        return hmtx;
    }

    private static byte[] BuildCmapTwoChars(ushort ch1, ushort ch2)
    {
        ushort low = Math.Min(ch1, ch2);
        ushort high = Math.Max(ch1, ch2);
        ushort lowGid = ch1 <= ch2 ? (ushort)1 : (ushort)2;
        ushort highGid = ch1 <= ch2 ? (ushort)2 : (ushort)1;

        byte[] cmap = new byte[52];
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(2, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(4, 2), 3);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(6, 2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(8, 4), 12);

        int sub = 12;
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(sub, 2), 4);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(sub + 2, 2), 40);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(sub + 6, 2), 6);

        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(sub + 14, 2), low);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(sub + 16, 2), high);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(sub + 18, 2), 0xFFFF);

        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(sub + 22, 2), low);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(sub + 24, 2), high);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(sub + 26, 2), 0xFFFF);

        BinaryPrimitives.WriteInt16BigEndian(cmap.AsSpan(sub + 28, 2), (short)(lowGid - low));
        BinaryPrimitives.WriteInt16BigEndian(cmap.AsSpan(sub + 30, 2), (short)(highGid - high));
        BinaryPrimitives.WriteInt16BigEndian(cmap.AsSpan(sub + 32, 2), 1);
        return cmap;
    }

    private static FontRegistry CreateIsolatedRegistry()
    {
        var reg = new FontRegistry(discoverSystemFonts: false);
        reg.RegisterFont("PrimaryUnit", BuildSyntheticOutlineSfnt('O', 'Q'), weight: 400);
        reg.RegisterFont("FallbackUnit", BuildSyntheticOutlineSfnt('Z', 'X'), weight: 400);
        return reg;
    }

    private static float ComputeMeanLitX(byte[] rgba, int width, int height)
    {
        double weightedX = 0;
        double sum = 0;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                byte r = rgba[((y * width) + x) * 4];
                if (r > 0)
                {
                    weightedX += x * r;
                    sum += r;
                }
            }
        }
        return sum > 0 ? (float)(weightedX / sum) : -1f;
    }

    /// <summary>
    /// 測試 TrueTypeGlyphOutlineDecoder 解碼空字形（GID 0）時應回傳空輪廓邊界集合
    /// </summary>
    [TestMethod]
    public void Given_EmptyGlyphIdZero_When_DecodeEdges_Then_ReturnsEmptyEdgeList()
    {
        // Arrange
        ParsedFont font = TrueTypeFontParser.Parse(BuildSyntheticOutlineSfnt());

        // Act
        IReadOnlyList<GlyphEdge> edges = TrueTypeGlyphOutlineDecoder.DecodeEdges(font, 0, 32f);

        // Assert
        Assert.AreEqual(0, edges.Count);
    }

    /// <summary>
    /// 測試 TrueTypeGlyphOutlineDecoder 解碼含二次貝茲曲線與內孔之簡單字形時應展開為非空螢幕座標線段
    /// </summary>
    [TestMethod]
    public void Given_SimpleGlyphWithQuadraticCurveAndHole_When_DecodeEdges_Then_ProducesFlattenedEdges()
    {
        // Arrange
        ParsedFont font = TrueTypeFontParser.Parse(BuildSyntheticOutlineSfnt());

        // Act
        IReadOnlyList<GlyphEdge> edges = TrueTypeGlyphOutlineDecoder.DecodeEdges(font, 1, 40f);

        // Assert
        Assert.IsTrue(edges.Count >= 8);
    }

    /// <summary>
    /// 測試 TrueTypeGlyphOutlineDecoder 解碼含縮放與位移矩陣之複合字形時應正確展開子元件線段
    /// </summary>
    [TestMethod]
    public void Given_CompositeGlyphWithScaleAndOffset_When_DecodeEdges_Then_ProducesScaledEdges()
    {
        // Arrange
        ParsedFont font = TrueTypeFontParser.Parse(BuildSyntheticOutlineSfnt());

        // Act
        IReadOnlyList<GlyphEdge> edges = TrueTypeGlyphOutlineDecoder.DecodeEdges(font, 2, 40f);

        // Assert
        Assert.IsTrue(edges.Count >= 8);
        Assert.IsTrue(edges.All(e => e.X0 >= 1f && e.X1 >= 1f));
    }

    /// <summary>
    /// 測試 TrueTypeGlyphRasterizer 光柵化中空簡單字形時應依非零纏繞規則保留中心鏤空（Alpha == 0）與實心邊框
    /// </summary>
    [TestMethod]
    public void Given_HollowSimpleGlyph_When_Rasterize_Then_CarvesInnerHoleAndProducesAntialiasedEdges()
    {
        // Arrange
        ParsedFont font = TrueTypeFontParser.Parse(BuildSyntheticOutlineSfnt());

        // Act
        RasterizedGlyph glyph = TrueTypeGlyphRasterizer.Rasterize(font, 1, 50f);

        // Assert
        Assert.IsFalse(glyph.IsEmpty);
        int centerAlpha = glyph.AlphaMask[((glyph.Height / 2) * glyph.Width) + (glyph.Width / 2)];
        Assert.AreEqual(0, centerAlpha);
        Assert.IsTrue(glyph.AlphaMask.Any(a => a is > 0 and < 255));
        Assert.IsTrue(glyph.AlphaMask.Any(a => a >= 240));
    }

    /// <summary>
    /// 測試 TrueTypeGlyphRasterizer 啟用合成粗體與合成斜體且傳入非正字號時之正反行為
    /// </summary>
    [TestMethod]
    public void Given_NonPositiveFontSize_When_Rasterize_Then_ReturnsEmptyGlyph()
    {
        // Arrange
        ParsedFont font = TrueTypeFontParser.Parse(BuildSyntheticOutlineSfnt());

        // Act
        RasterizedGlyph glyph = TrueTypeGlyphRasterizer.Rasterize(font, 1, 0f, synthBold: true, synthItalic: true);

        // Assert
        Assert.IsTrue(glyph.IsEmpty);
    }

    /// <summary>
    /// 測試 TrueTypeGlyphRasterizer 啟用合成粗斜體渲染字形時應產出寬於常規字形的抗鋸齒點陣
    /// </summary>
    [TestMethod]
    public void Given_SyntheticBoldAndItalicFlags_When_Rasterize_Then_ExpandsGlyphMask()
    {
        // Arrange
        ParsedFont font = TrueTypeFontParser.Parse(BuildSyntheticOutlineSfnt());
        RasterizedGlyph regular = TrueTypeGlyphRasterizer.Rasterize(font, 1, 40f, synthBold: false, synthItalic: false);

        // Act
        RasterizedGlyph styled = TrueTypeGlyphRasterizer.Rasterize(font, 1, 40f, synthBold: true, synthItalic: true);

        // Assert
        Assert.IsFalse(styled.IsEmpty);
        Assert.IsTrue(styled.Width > regular.Width);
    }

    /// <summary>
    /// 測試 FontRegistry 在主字型缺少字碼時應自動回退查詢次要註冊字型並找到對應字形
    /// </summary>
    [TestMethod]
    public void Given_MissingGlyphInPrimaryFont_When_TryResolveGlyph_Then_FallsBackToSecondaryFont()
    {
        // Arrange
        FontRegistry reg = CreateIsolatedRegistry();

        // Act
        bool found = reg.TryResolveGlyph("PrimaryUnit", 400, false, 'Z',
            out RegisteredFontFace? resolvedFace, out ushort gid, out _, out _);

        // Assert
        Assert.IsTrue(found);
        Assert.IsNotNull(resolvedFace);
        Assert.AreEqual("FallbackUnit", resolvedFace.FamilyName);
        Assert.AreEqual((ushort)1, gid);
    }

    /// <summary>
    /// 測試 FontRegistry.RegisterFont 傳入空白家族名稱時應拋出 ArgumentException
    /// </summary>
    [TestMethod]
    public void Given_BlankFamilyName_When_RegisterFont_Then_ThrowsArgumentException()
    {
        // Arrange
        var reg = new FontRegistry(discoverSystemFonts: false);
        byte[] sfnt = BuildSyntheticOutlineSfnt();

        // Act
        Action act = () => reg.RegisterFont("  ", sfnt);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>
    /// 測試 TextLayoutEngine.MeasureText 套用 LetterSpacing 字距加寬後總寬度應精準增加
    /// </summary>
    [TestMethod]
    public void Given_PositiveLetterSpacing_When_MeasureText_Then_IncreasesMeasuredWidth()
    {
        // Arrange
        FontRegistry reg = CreateIsolatedRegistry();
        var tightStyle = new TextStyle("PrimaryUnit", 20f, Color.White, LetterSpacing: 0f);
        var wideStyle = tightStyle with { LetterSpacing = 5f };

        // Act
        SizeF tightSize = TextLayoutEngine.MeasureText("OOO", in tightStyle, registry: reg);
        SizeF wideSize = TextLayoutEngine.MeasureText("OOO", in wideStyle, registry: reg);

        // Assert
        Assert.IsTrue(wideSize.Width > tightSize.Width + 9f);
    }

    /// <summary>
    /// 測試 TextLayoutEngine.MeasureText 啟用 WordWrap 且限定較窄寬度時應折行並增加總高度
    /// </summary>
    [TestMethod]
    public void Given_NarrowMaxWidthAndWordWrap_When_MeasureText_Then_WrapsOntoMultipleLines()
    {
        // Arrange
        FontRegistry reg = CreateIsolatedRegistry();
        var single = new TextStyle("PrimaryUnit", 20f, Color.White, WordWrap: false);
        var wrapped = single with { WordWrap = true };

        // Act
        SizeF singleSize = TextLayoutEngine.MeasureText("OO OO OO", in single, maxWidth: 40f, registry: reg);
        SizeF wrapSize = TextLayoutEngine.MeasureText("OO OO OO", in wrapped, maxWidth: 40f, registry: reg);

        // Assert
        Assert.IsTrue(wrapSize.Height > singleSize.Height * 1.5f);
    }

    /// <summary>
    /// 測試 TextLayoutEngine.DrawText 啟用 Ellipsis 截斷時應於目標寬度內截斷輸出且不溢位右側邊界
    /// </summary>
    [TestMethod]
    public void Given_OverflowingTextWithEllipsis_When_DrawText_Then_RendersWithinRightBound()
    {
        // Arrange
        FontRegistry reg = CreateIsolatedRegistry();
        byte[] rgba = new byte[120 * 48 * 4];
        var style = new TextStyle("PrimaryUnit", 20f, Color.White, Ellipsis: true);

        // Act
        TextLayoutEngine.DrawText(rgba, 120, 48, "OOOOOOOOOO", new RectF(8f, 8f, 44f, 32f), in style, 1f, new RectF(0f, 0f, 120f, 48f), reg);

        // Assert
        bool hasAnyOutside = false;
        for (int y = 0; y < 48; y++)
        {
            for (int x = 60; x < 120; x++)
            {
                if (rgba[((y * 120) + x) * 4 + 3] > 0) hasAnyOutside = true;
            }
        }
        Assert.IsFalse(hasAnyOutside);
        Assert.IsTrue(ComputeMeanLitX(rgba, 120, 48) > 0f);
    }

    /// <summary>
    /// 測試 TextLayoutEngine.DrawText 使用 Left 對齊時像素質心應偏左側起始區
    /// </summary>
    [TestMethod]
    public void Given_LeftAlignment_When_DrawText_Then_RendersPixelsNearLeftEdge()
    {
        // Arrange
        FontRegistry reg = CreateIsolatedRegistry();
        byte[] rgba = new byte[160 * 40 * 4];
        var style = new TextStyle("PrimaryUnit", 20f, Color.White, Align: TextAlign.Left);

        // Act
        TextLayoutEngine.DrawText(rgba, 160, 40, "O", new RectF(10f, 4f, 140f, 32f), in style, 1f, new RectF(0f, 0f, 160f, 40f), reg);

        // Assert
        float meanX = ComputeMeanLitX(rgba, 160, 40);
        Assert.IsTrue(meanX is > 10f and < 35f);
    }

    /// <summary>
    /// 測試 TextLayoutEngine.DrawText 使用 Center 對齊時像素質心應落在容器水平中央
    /// </summary>
    [TestMethod]
    public void Given_CenterAlignment_When_DrawText_Then_RendersPixelsInHorizontalCenter()
    {
        // Arrange
        FontRegistry reg = CreateIsolatedRegistry();
        byte[] rgba = new byte[160 * 40 * 4];
        var style = new TextStyle("PrimaryUnit", 20f, Color.White, Align: TextAlign.Center);

        // Act
        TextLayoutEngine.DrawText(rgba, 160, 40, "O", new RectF(10f, 4f, 140f, 32f), in style, 1f, new RectF(0f, 0f, 160f, 40f), reg);

        // Assert
        float meanX = ComputeMeanLitX(rgba, 160, 40);
        Assert.IsTrue(meanX is > 60f and < 100f);
    }

    /// <summary>
    /// 測試 TextLayoutEngine.DrawText 使用 Right 對齊時像素質心應靠右側邊緣
    /// </summary>
    [TestMethod]
    public void Given_RightAlignment_When_DrawText_Then_RendersPixelsNearRightEdge()
    {
        // Arrange
        FontRegistry reg = CreateIsolatedRegistry();
        byte[] rgba = new byte[160 * 40 * 4];
        var style = new TextStyle("PrimaryUnit", 20f, Color.White, Align: TextAlign.Right);

        // Act
        TextLayoutEngine.DrawText(rgba, 160, 40, "O", new RectF(10f, 4f, 140f, 32f), in style, 1f, new RectF(0f, 0f, 160f, 40f), reg);

        // Assert
        float meanX = ComputeMeanLitX(rgba, 160, 40);
        Assert.IsTrue(meanX > 125f);
    }

    /// <summary>
    /// 測試 TextLayoutEngine.DrawText 啟用 Underline 時應在字元基線下方繪製連續底線像素
    /// </summary>
    [TestMethod]
    public void Given_UnderlineEnabled_When_DrawText_Then_DrawsHorizontalUnderlineRule()
    {
        // Arrange
        FontRegistry reg = CreateIsolatedRegistry();
        byte[] plain = new byte[100 * 50 * 4];
        byte[] underlined = new byte[100 * 50 * 4];
        var stylePlain = new TextStyle("PrimaryUnit", 24f, Color.White, Underline: false);
        var styleUl = stylePlain with { Underline = true };
        var box = new RectF(8f, 4f, 80f, 40f);
        var clip = new RectF(0f, 0f, 100f, 50f);

        // Act
        TextLayoutEngine.DrawText(plain, 100, 50, "OO", box, in stylePlain, 1f, clip, reg);
        TextLayoutEngine.DrawText(underlined, 100, 50, "OO", box, in styleUl, 1f, clip, reg);

        // Assert
        Assert.IsTrue(underlined.Count(b => b > 0) > plain.Count(b => b > 0));
    }

    /// <summary>
    /// 測試 TextLayoutEngine.DrawText 啟用 Strikethrough 時應於字形中段疊加刪除線像素
    /// </summary>
    [TestMethod]
    public void Given_StrikethroughEnabled_When_DrawText_Then_DrawsHorizontalStrikeRule()
    {
        // Arrange
        FontRegistry reg = CreateIsolatedRegistry();
        byte[] plain = new byte[100 * 50 * 4];
        byte[] struck = new byte[100 * 50 * 4];
        var stylePlain = new TextStyle("PrimaryUnit", 24f, Color.White, Strikethrough: false);
        var styleStrike = stylePlain with { Strikethrough = true };
        var box = new RectF(8f, 4f, 80f, 40f);
        var clip = new RectF(0f, 0f, 100f, 50f);

        // Act
        TextLayoutEngine.DrawText(plain, 100, 50, "O", box, in stylePlain, 1f, clip, reg);
        TextLayoutEngine.DrawText(struck, 100, 50, "O", box, in styleStrike, 1f, clip, reg);

        // Assert
        Assert.IsTrue(struck.Count(b => b > 0) > plain.Count(b => b > 0));
    }

    /// <summary>
    /// 測試 TextLayoutEngine.DrawText 設定 ShadowColor 與 OutlineColor 時應渲染陰影與文字描邊像素
    /// </summary>
    [TestMethod]
    public void Given_OutlineAndShadowColors_When_DrawText_Then_CompositesShadowAndOutlinePixels()
    {
        // Arrange
        FontRegistry reg = CreateIsolatedRegistry();
        byte[] rgba = new byte[100 * 60 * 4];
        var style = new TextStyle(
            "PrimaryUnit",
            28f,
            Color.White,
            ShadowColor: Color.Rgb(20, 40, 220),
            ShadowOffsetX: 4f,
            ShadowOffsetY: 4f,
            OutlineColor: Color.Rgb(255, 60, 40),
            OutlineWidth: 2f);

        // Act
        TextLayoutEngine.DrawText(rgba, 100, 60, "O", new RectF(16f, 10f, 68f, 40f), in style, 1f, new RectF(0f, 0f, 100f, 60f), reg);

        // Assert
        bool hasWhiteFill = false;
        bool hasRedOutline = false;
        for (int i = 0; i < rgba.Length; i += 4)
        {
            if (rgba[i] > 230 && rgba[i + 1] > 230 && rgba[i + 2] > 230) hasWhiteFill = true;
            if (rgba[i] > 180 && rgba[i + 1] < 90 && rgba[i + 2] < 90) hasRedOutline = true;
        }
        Assert.IsTrue(hasWhiteFill && hasRedOutline);
    }

    /// <summary>
    /// 測試 GraphicsSurface.CreateSoftware 渲染中英混排文字（含繁體中文）時應成功透過字型回退繪製清晰像素
    /// </summary>
    [TestMethod]
    public void Given_SoftwareSurface_When_DrawMixedEnglishAndTraditionalChinese_Then_RendersCrispText()
    {
        // Arrange
        using GraphicsSurface surface = GraphicsSurface.CreateSoftware(260, 64);
        byte[] rgba = new byte[260 * 64 * 4];

        // Act
        using (FrameCanvas frame = surface.BeginFrame())
        {
            frame.Clear(Color.Black);
            frame.DrawText("Morion 繁體中文", new RectF(12f, 12f, 236f, 40f),
                new TextStyle("Segoe UI", 22f, Color.White, Weight: 600));
        }
        surface.TryCopyRgba(rgba);

        // Assert
        int litPixels = 0;
        for (int i = 0; i < rgba.Length; i += 4)
        {
            if (rgba[i] > 40) litPixels++;
        }
        Assert.IsTrue(litPixels > 120);
    }

    /// <summary>
    /// 測試 FontRegistry 掃描含雙子字型之 TrueType Collection (.ttc) 並依繁體中文回退順序解析對應字形
    /// </summary>
    [TestMethod]
    public void Given_TtcCollectionWithTraditionalChineseFace_When_DiscoveringAndResolvingCjk_Then_LoadsExactTtcSubFace()
    {
        // Arrange
        string tempDir = Path.Combine(Path.GetTempPath(), "morion_ttc_font_test");
        Directory.CreateDirectory(tempDir);
        string ttcPath = Path.Combine(tempDir, "MockNotoCJK.ttc");
        try
        {
            byte[] jpFace = BuildSyntheticSfntWithFamilyName("Noto Sans CJK JP", 'あ', 'い');
            byte[] tcFace = BuildSyntheticSfntWithFamilyName("Noto Sans CJK TC", '繁', '體');
            byte[] ttc = BuildTwoFaceTtc(jpFace, tcFace);
            File.WriteAllBytes(ttcPath, ttc);

            var reg = new FontRegistry(discoverSystemFonts: false);
            reg.RegisterFont("Ubuntu", BuildSyntheticOutlineSfnt('A', 'B'), weight: 400);
            int added = reg.DiscoverDirectoryCandidates(tempDir);

            // Act
            bool okFan = reg.TryResolveGlyph("Segoe UI", 400, false, '繁', out RegisteredFontFace? faceFan, out ushort gidFan, out _, out _);
            bool okTi = reg.TryResolveGlyph("Segoe UI", 400, false, '體', out RegisteredFontFace? faceTi, out ushort gidTi, out _, out _);

            // Assert
            Assert.AreEqual(2, added);
            Assert.IsTrue(okFan && okTi);
            Assert.IsNotNull(faceFan);
            Assert.IsNotNull(faceTi);
            Assert.AreEqual("Noto Sans CJK TC", faceFan.FamilyName);
            Assert.AreNotEqual(0, gidFan);
            Assert.AreNotEqual(0, gidTi);
            Assert.AreNotEqual(gidFan, gidTi);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static byte[] BuildSyntheticSfntWithFamilyName(string familyName, char ch1, char ch2)
    {
        byte[] baseSfnt = BuildSyntheticOutlineSfnt(ch1, ch2);
        ushort origCount = BinaryPrimitives.ReadUInt16BigEndian(baseSfnt.AsSpan(4, 2));
        byte[] nameTable = BuildSimpleNameTable(familyName);
        int nameLenPadded = (nameTable.Length + 3) & ~3;

        int newHeaderLen = 12 + ((origCount + 1) * 16);
        int origHeaderLen = 12 + (origCount * 16);
        int shift = 16;
        int totalLen = baseSfnt.Length + shift + nameLenPadded;
        byte[] outBytes = new byte[totalLen];

        Buffer.BlockCopy(baseSfnt, 0, outBytes, 0, 12);
        BinaryPrimitives.WriteUInt16BigEndian(outBytes.AsSpan(4, 2), (ushort)(origCount + 1));

        for (int i = 0; i < origCount; i++)
        {
            int srcOff = 12 + (i * 16);
            int dstOff = 12 + (i * 16);
            Buffer.BlockCopy(baseSfnt, srcOff, outBytes, dstOff, 16);
            uint oldOffset = BinaryPrimitives.ReadUInt32BigEndian(baseSfnt.AsSpan(srcOff + 8, 4));
            BinaryPrimitives.WriteUInt32BigEndian(outBytes.AsSpan(dstOff + 8, 4), oldOffset + (uint)shift);
        }

        int newRecOff = 12 + (origCount * 16);
        uint nameOffset = (uint)(baseSfnt.Length + shift);
        BinaryPrimitives.WriteUInt32BigEndian(outBytes.AsSpan(newRecOff, 4), 0x6E616D65u); // 'name'
        BinaryPrimitives.WriteUInt32BigEndian(outBytes.AsSpan(newRecOff + 8, 4), nameOffset);
        BinaryPrimitives.WriteUInt32BigEndian(outBytes.AsSpan(newRecOff + 12, 4), (uint)nameTable.Length);

        Buffer.BlockCopy(baseSfnt, origHeaderLen, outBytes, newHeaderLen, baseSfnt.Length - origHeaderLen);
        Buffer.BlockCopy(nameTable, 0, outBytes, (int)nameOffset, nameTable.Length);
        return outBytes;
    }

    private static byte[] BuildSimpleNameTable(string familyName)
    {
        byte[] strBytes = System.Text.Encoding.BigEndianUnicode.GetBytes(familyName);
        int len = 6 + 12 + strBytes.Length;
        byte[] tbl = new byte[len];
        BinaryPrimitives.WriteUInt16BigEndian(tbl.AsSpan(2, 2), 1);  // count = 1
        BinaryPrimitives.WriteUInt16BigEndian(tbl.AsSpan(4, 2), 18); // stringOffset
        BinaryPrimitives.WriteUInt16BigEndian(tbl.AsSpan(6, 2), 3);  // Windows platform
        BinaryPrimitives.WriteUInt16BigEndian(tbl.AsSpan(8, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(tbl.AsSpan(12, 2), 1); // Family name (ID 1)
        BinaryPrimitives.WriteUInt16BigEndian(tbl.AsSpan(14, 2), (ushort)strBytes.Length);
        BinaryPrimitives.WriteUInt16BigEndian(tbl.AsSpan(16, 2), 0);
        Buffer.BlockCopy(strBytes, 0, tbl, 18, strBytes.Length);
        return tbl;
    }

    private static byte[] BuildTwoFaceTtc(byte[] face0, byte[] face1)
    {
        const uint headerSize = 20; // 12 + 2*4
        byte[] outBytes = new byte[headerSize + face0.Length + face1.Length];
        BinaryPrimitives.WriteUInt32BigEndian(outBytes.AsSpan(0, 4), 0x74746366u); // 'ttcf'
        BinaryPrimitives.WriteUInt32BigEndian(outBytes.AsSpan(4, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt32BigEndian(outBytes.AsSpan(8, 4), 2u);
        uint off0 = headerSize;
        uint off1 = headerSize + (uint)face0.Length;
        BinaryPrimitives.WriteUInt32BigEndian(outBytes.AsSpan(12, 4), off0);
        BinaryPrimitives.WriteUInt32BigEndian(outBytes.AsSpan(16, 4), off1);
        CopyAndShiftSfntTables(face0, outBytes, (int)off0);
        CopyAndShiftSfntTables(face1, outBytes, (int)off1);
        return outBytes;
    }

    /// <summary>
    /// 測試 FontRegistry 讀取損毀或無效字型檔案失敗後應快取失敗路徑，避免後續重複讀取磁碟
    /// </summary>
    [TestMethod]
    public void Given_MalformedFontFile_When_TryRegisterFontFileCalledRepeatedly_Then_CachesFailureAndReturnsFalse()
    {
        // Arrange
        string tempDir = Path.Combine(Path.GetTempPath(), "morion-gfx-font-fail-cache-test");
        Directory.CreateDirectory(tempDir);
        string fontPath = Path.Combine(tempDir, "broken.ttf");
        try
        {
            File.WriteAllBytes(fontPath, [0, 1, 2, 3, 4, 5, 6, 7]);
            var reg = new FontRegistry(discoverSystemFonts: false);

            // Act
            bool firstAttempt = reg.TryRegisterFontFile("BrokenUnit", fontPath, 400, false, 0);
            File.WriteAllBytes(fontPath, BuildSyntheticSfntWithFamilyName("BrokenUnit", 'A', 'B'));
            bool secondAttempt = reg.TryRegisterFontFile("BrokenUnit", fontPath, 400, false, 0);

            // Assert
            Assert.IsFalse(firstAttempt);
            Assert.IsFalse(secondAttempt);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    /// <summary>
    /// 測試 CffGlyphOutlineDecoder 解碼含 FDArray、FDSelect (Format 3)、LocalSubrs 與 16.16 定點數 (op 255) 之 CID CFF 字型時應正確執行子常式並產出有界輪廓
    /// </summary>
    [TestMethod]
    public void Given_CidKeyedCffWithFdArrayAndFixedPoint_When_DecodeEdges_Then_ExecutesLocalSubrAndProducesBoundedOutline()
    {
        // Arrange
        byte[] otf = BuildSyntheticCidKeyedCffFont();
        ParsedFont font = TrueTypeFontParser.Parse(otf);

        // Act
        Morion.Graphics.Vectors.VectorPath path = CffGlyphOutlineDecoder.DecodeToVectorPath(font, glyphId: 1, fontSizePx: 20f);
        List<GlyphEdge> edges = CffGlyphOutlineDecoder.DecodeEdges(font, glyphId: 1, fontSizePx: 20f);

        // Assert
        Assert.IsTrue(font.IsCffOpenType);
        Assert.IsFalse(path.IsEmpty);
        Assert.AreEqual(3, edges.Count, $"Expected 3 non-horizontal edges including diagonal subr0 (got {edges.Count}).");
        foreach (GlyphEdge e in edges)
        {
            Assert.IsTrue(e.X0 is >= 0f and <= 20f && e.X1 is >= 0f and <= 20f, $"X coordinate out of expected [0, 20] bounds: {e}");
            Assert.IsTrue(e.Y0 is >= -20f and <= 0f && e.Y1 is >= -20f and <= 0f, $"Y coordinate out of expected [-20, 0] bounds: {e}");
        }
    }

    private static byte[] BuildSyntheticCidKeyedCffFont()
    {
        static byte[] MakeIndex(IReadOnlyList<byte[]> items)
        {
            if (items.Count == 0) return [0, 0];
            using var ms = new MemoryStream();
            Span<byte> b2 = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(b2, (ushort)items.Count);
            ms.Write(b2);
            ms.WriteByte(2); // offSize = 2
            int off = 1;
            BinaryPrimitives.WriteUInt16BigEndian(b2, (ushort)off);
            ms.Write(b2);
            foreach (byte[] it in items)
            {
                off += it.Length;
                BinaryPrimitives.WriteUInt16BigEndian(b2, (ushort)off);
                ms.Write(b2);
            }
            foreach (byte[] it in items) ms.Write(it);
            return ms.ToArray();
        }

        static byte[] Int32Op(int v)
        {
            byte[] b = new byte[5];
            b[0] = 29;
            BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(1, 4), v);
            return b;
        }

        byte[] nameIdx = MakeIndex([Encoding.ASCII.GetBytes("CidTest")]);
        byte[] strIdx = MakeIndex([]);
        byte[] gSubrIdx = MakeIndex([]);
        byte[] subr0 = [255, 0x00, 0xC8, 0x00, 0x00, 189, 5, 11]; // 200.0 (16.16 fixed), 50, rlineto, return
        byte[] localSubrsFd1 = MakeIndex([subr0]);
        byte[] privFd1 = [.. Int32Op(6), 19]; // Subrs rel offset = 6

        byte[] gid0 = [14];
        byte[] gid1 = [239, 239, 21, 32, 10, 139, 28, 0x00, 0xC8, 5, 28, 0xFF, 0x38, 139, 5, 14];
        byte[] gid2 = [14];
        byte[] charStrings = MakeIndex([gid0, gid1, gid2]);

        // FDSelect Format 3: GID 0 -> FD 0, GID 1..2 -> FD 1, sentinel=3
        byte[] fdSelect = [3, 0, 2, 0, 0, 0, 0, 1, 1, 0, 3];

        // Fixed header + Name + TopDICT(20B inside INDEX of 2+1+4+20=27B) + String + GSubrs + FDSelect
        const int hdrLen = 4;
        const int topDictIdxLen = 2 + 1 + 4 + 20; // count(2)+offSize(1)+2*u16(4)+20B = 27B
        int fdSelectOff = hdrLen + nameIdx.Length + topDictIdxLen + strIdx.Length + gSubrIdx.Length;
        int fdArrayOff = fdSelectOff + fdSelect.Length;
        // FDArray: 2 dicts (FD0 empty=[], FD1=privSize+privOff+op18 => 11B): 2+1+6+11 = 20B
        const int fdArrayLen = 2 + 1 + 6 + 11;
        int priv1Off = fdArrayOff + fdArrayLen;
        int charStringsOff = priv1Off + privFd1.Length + localSubrsFd1.Length;

        byte[] topDict = [.. Int32Op(charStringsOff), 17, .. Int32Op(fdArrayOff), 12, 36, .. Int32Op(fdSelectOff), 12, 37];
        byte[] topDictIdx = MakeIndex([topDict]);
        byte[] fd0Dict = [];
        byte[] fd1Dict = [.. Int32Op(privFd1.Length), .. Int32Op(priv1Off), 18];
        byte[] fdArray = MakeIndex([fd0Dict, fd1Dict]);

        using var cffMs = new MemoryStream();
        cffMs.Write([1, 0, 4, 1]);
        cffMs.Write(nameIdx);
        cffMs.Write(topDictIdx);
        cffMs.Write(strIdx);
        cffMs.Write(gSubrIdx);
        cffMs.Write(fdSelect);
        cffMs.Write(fdArray);
        cffMs.Write(privFd1);
        cffMs.Write(localSubrsFd1);
        cffMs.Write(charStrings);
        byte[] cffTable = cffMs.ToArray();

        var tables = new (string Tag, byte[] Data)[]
        {
            ("CFF ", cffTable),
            ("cmap", BuildCmapTwoChars('A', 'B')),
            ("head", BuildHeadTable()),
            ("hhea", BuildHheaTable()),
            ("hmtx", BuildHmtxTable()),
            ("maxp", BuildMaxpTable())
        };

        int headerSize = 12 + (tables.Length * 16);
        int totalSize = headerSize + tables.Sum(t => (t.Data.Length + 3) & ~3);
        byte[] sfnt = new byte[totalSize];
        BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(0, 4), 0x4F54544Fu); // "OTTO"
        BinaryPrimitives.WriteUInt16BigEndian(sfnt.AsSpan(4, 2), (ushort)tables.Length);

        int dataPos = headerSize;
        for (int i = 0; i < tables.Length; i++)
        {
            int recPos = 12 + (i * 16);
            Encoding.ASCII.GetBytes(tables[i].Tag, sfnt.AsSpan(recPos, 4));
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(recPos + 8, 4), (uint)dataPos);
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(recPos + 12, 4), (uint)tables[i].Data.Length);
            tables[i].Data.CopyTo(sfnt, dataPos);
            dataPos += (tables[i].Data.Length + 3) & ~3;
        }
        return sfnt;
    }

    private static void CopyAndShiftSfntTables(byte[] sfnt, byte[] dst, int baseOffset)
    {
        Buffer.BlockCopy(sfnt, 0, dst, baseOffset, sfnt.Length);
        ushort count = BinaryPrimitives.ReadUInt16BigEndian(sfnt.AsSpan(4, 2));
        for (int i = 0; i < count; i++)
        {
            int recOff = baseOffset + 12 + (i * 16);
            uint relOff = BinaryPrimitives.ReadUInt32BigEndian(sfnt.AsSpan(12 + (i * 16) + 8, 4));
            BinaryPrimitives.WriteUInt32BigEndian(dst.AsSpan(recOff + 8, 4), relOff + (uint)baseOffset);
        }
    }
}
