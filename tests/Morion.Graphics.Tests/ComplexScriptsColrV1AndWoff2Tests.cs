using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Typography;

namespace Morion.Graphics.Tests;

[TestClass]
public class ComplexScriptsColrV1AndWoff2Tests
{
    /// <summary>驗證 ComplexScriptShaper.ReverseRtlPreservingClusters 可於反轉希伯來文 RTL 順序時保持字形與音調組合標記不分拆。</summary>
    [TestMethod]
    public void Given_HebrewTextWithNiqqudDiacritics_When_ReverseRtlPreservingClusters_Then_ReversesOrderWhileKeepingClustersIntact()
    {
        // Arrange
        // א (0x05D0) + Kamatz (0x05B8), ב (0x05D1) + Dagesh (0x05BC)
        int[] cps = [0x05D0, 0x05B8, 0x05D1, 0x05BC];
        var sb = new StringBuilder();

        // Act
        ComplexScriptShaper.ReverseRtlPreservingClusters(cps, cp => cp, sb);

        // Assert
        Assert.AreEqual("\u05D1\u05BC\u05D0\u05B8", sb.ToString());
    }

    /// <summary>驗證 ComplexScriptShaper.ShapeThai 可將泰語聲調符號重排至上位母音之後，符合 mkmk 疊加規則。</summary>
    [TestMethod]
    public void Given_ThaiToneMarkBeforeAboveVowel_When_ShapeThai_Then_ReordersAboveVowelFirst()
    {
        // Arrange
        string input = "\u0E01\u0E48\u0E35";

        // Act
        string shaped = ComplexScriptShaper.ShapeThai(input);

        // Assert
        Assert.AreEqual("\u0E01\u0E35\u0E48", shaped);
    }

    /// <summary>驗證 ComplexScriptShaper.ShapeDevanagari 可將天城文前置短 i 母音 (U+093F) 移至音節首部。</summary>
    [TestMethod]
    public void Given_DevanagariConsonantWithShortIMatra_When_ShapeDevanagari_Then_MovesMatraBeforeConsonant()
    {
        // Arrange
        string input = "\u0915\u093F";

        // Act
        string shaped = ComplexScriptShaper.ShapeDevanagari(input);

        // Assert
        Assert.AreEqual("\u093F\u0915", shaped);
    }

    /// <summary>驗證 ComplexScriptShaper.ShapeThai 與 ShapeDevanagari 遇到純 ASCII 字串時應原樣回傳（邊界）。</summary>
    [TestMethod]
    public void Given_PureAsciiText_When_ShapeComplexScripts_Then_ReturnsUnchangedText()
    {
        // Arrange
        string ascii = "Morion123!";

        // Act
        string actual = ComplexScriptShaper.ShapeDevanagari(ComplexScriptShaper.ShapeThai(ascii));

        // Assert
        Assert.AreEqual(ascii, actual);
    }

    /// <summary>驗證 OpenTypeFeatures 與 ApplySequenceSubstitutions 支援 DiscretionaryLigatures 與 ComplexScriptShaping 旗標。</summary>
    [TestMethod]
    public void Given_OpenTypeTableWithComplexAndDligRules_When_ApplySequenceSubstitutions_Then_SubstitutesLigaturesAndMarks()
    {
        // Arrange
        var dligRules = new Dictionary<ushort, List<LigatureSubstitutionRule>>
        {
            [10] = [new LigatureSubstitutionRule([11], 99)]
        };
        var abvsSingle = new Dictionary<ushort, ushort> { [12] = 77 };
        var table = new OpenTypeFeatureTable(
            new Dictionary<string, Dictionary<ushort, ushort>>(StringComparer.OrdinalIgnoreCase) { ["abvs"] = abvsSingle },
            new Dictionary<uint, (short, short)>(),
            gsubLigatures: new Dictionary<string, Dictionary<ushort, List<LigatureSubstitutionRule>>>(StringComparer.OrdinalIgnoreCase) { ["dlig"] = dligRules });
        int[] cps = ['c', 't', 'x'];
        ushort[] gids = [10, 11, 12];

        // Act
        List<SubstitutedGlyphEntry> output = table.ApplySequenceSubstitutions(
            cps, gids, OpenTypeFeatures.DiscretionaryLigatures | OpenTypeFeatures.ComplexScriptShaping);

        // Assert
        Assert.AreEqual(2, output.Count);
        Assert.AreEqual((ushort)99, output[0].GlyphId);
        Assert.AreEqual((ushort)77, output[1].GlyphId);
    }

    /// <summary>驗證 ColorFontRenderer 可渲染 OpenType COLR v1 (PaintSolid) 與 CPAL 調色盤之向量彩色字形。</summary>
    [TestMethod]
    public void Given_SyntheticColrV1Font_When_TryDrawColorGlyph_Then_DrawsColoredVectorPixels()
    {
        // Arrange
        ParsedFont font = BuildSyntheticColorFont(includeColrV1: true, includeSvg: false, gzipSvg: false);
        byte[] buffer = new byte[64 * 64 * 4];
        var clip = new RectF(0f, 0f, 64f, 64f);

        // Act
        bool hasColor = ColorFontRenderer.HasColorGlyph(font, 1);
        bool drawn = ColorFontRenderer.TryDrawColorGlyph(buffer, 64, 64, font, 1, 48f, 8f, 52f, Color.Black, clip);

        // Assert
        Assert.IsTrue(hasColor);
        Assert.IsTrue(drawn);
        Assert.IsTrue(ContainsReddishPixel(buffer), "COLR v1 PaintSolid should paint red/orange palette color.");
    }

    /// <summary>驗證 ColorFontRenderer 可渲染 OpenType SVG 表內含 GZip 壓縮的彩色向量字形。</summary>
    [TestMethod]
    public void Given_SyntheticGzipOpenTypeSvgFont_When_TryDrawColorGlyph_Then_DecompressesAndDrawsSvgPixels()
    {
        // Arrange
        ParsedFont font = BuildSyntheticColorFont(includeColrV1: false, includeSvg: true, gzipSvg: true);
        byte[] buffer = new byte[64 * 64 * 4];
        var clip = new RectF(0f, 0f, 64f, 64f);

        // Act
        bool drawn = ColorFontRenderer.TryDrawColorGlyph(buffer, 64, 64, font, 1, 48f, 8f, 52f, Color.Black, clip);

        // Assert
        Assert.IsTrue(drawn);
        Assert.IsTrue(ContainsReddishPixel(buffer), "GZip OpenType SVG glyph should paint SVG rect.");
    }

    /// <summary>驗證 ColorFontRenderer 查詢不存在的彩色字形編號時應安全回傳 false（反向）。</summary>
    [TestMethod]
    public void Given_GlyphWithoutColorTables_When_TryDrawColorGlyph_Then_ReturnsFalse()
    {
        // Arrange
        ParsedFont font = BuildSyntheticColorFont(includeColrV1: false, includeSvg: false, gzipSvg: false);
        byte[] buffer = new byte[32 * 32 * 4];

        // Act
        bool drawn = ColorFontRenderer.TryDrawColorGlyph(buffer, 32, 32, font, 1, 24f, 4f, 26f, Color.Black, new RectF(0f, 0f, 32f, 32f));

        // Assert
        Assert.IsFalse(drawn);
    }

    /// <summary>驗證 WoffFontDecoder.DecodeWoff2 可重組 Section 5.1 轉換後之 glyf/loca 並解析出非空向量輪廓。</summary>
    [TestMethod]
    public void Given_ValidWoff2WithTransformedGlyf_When_DecodeWoff2AndParse_Then_ReconstructsGlyphOutline()
    {
        // Arrange
        byte[] woff2 = BuildSyntheticWoff2WithTransformedGlyf();

        // Act
        byte[] sfnt = WoffFontDecoder.DecodeWoff2(woff2);
        ParsedFont font = TrueTypeFontParser.Parse(sfnt);

        // Assert
        Assert.IsTrue(font.NumGlyphs >= 2);
        Assert.IsFalse(TrueTypeGlyphOutlineDecoder.DecodeToVectorPath(font, 1, 32f, 0f, 32f).IsEmpty);
    }

    /// <summary>驗證 WoffFontDecoder.DecodeWoff2 遇到截斷損壞的標頭時應拋出 InvalidDataException。</summary>
    [TestMethod]
    public void Given_TruncatedWoff2Bytes_When_DecodeWoff2_Then_ThrowsInvalidDataException()
    {
        // Arrange
        byte[] badWoff2 = "wOF2\0\x01\0\0"u8.ToArray();

        // Act
        Action act = () => WoffFontDecoder.DecodeWoff2(badWoff2);

        // Assert
        Assert.ThrowsException<InvalidDataException>(act);
    }

    private static bool ContainsReddishPixel(byte[] buffer)
    {
        for (int i = 0; i + 3 < buffer.Length; i += 4)
        {
            if (buffer[i + 3] > 20 && buffer[i] > 180) return true;
        }
        return false;
    }

    private static ParsedFont BuildSyntheticColorFont(bool includeColrV1, bool includeSvg, bool gzipSvg)
    {
        var tables = new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["head"] = BuildHeadTable(indexToLocFormat: 1),
            ["hhea"] = BuildHheaTable(1),
            ["maxp"] = BuildMaxpTable(2),
            ["hmtx"] = BuildHmtxTable(2),
            ["cmap"] = BuildCmapFormat4('A', 1),
            ["loca"] = new byte[12], // 3 offsets * 4 bytes (0, 0, glyphLen)
            ["glyf"] = BuildSimpleTriangleGlyf()
        };
        // Set loca[2] = glyf.Length
        BinaryPrimitives.WriteUInt32BigEndian(tables["loca"].AsSpan(8, 4), (uint)tables["glyf"].Length);

        if (includeColrV1)
        {
            // CPAL v0: 1 palette, 1 color = Red RGBA (255, 20, 20, 255 -> BGRA in CPAL)
            byte[] cpal = new byte[16];
            BinaryPrimitives.WriteUInt16BigEndian(cpal.AsSpan(0, 2), 0); // version
            BinaryPrimitives.WriteUInt16BigEndian(cpal.AsSpan(2, 2), 1); // numPaletteEntries
            BinaryPrimitives.WriteUInt16BigEndian(cpal.AsSpan(4, 2), 1); // numPalettes
            BinaryPrimitives.WriteUInt16BigEndian(cpal.AsSpan(6, 2), 1); // numColorRecords
            BinaryPrimitives.WriteUInt32BigEndian(cpal.AsSpan(8, 4), 12); // offsetFirstColorRecord
            cpal[12] = 20; cpal[13] = 20; cpal[14] = 255; cpal[15] = 255; // BGRA

            // COLR v1: header (34 bytes) + BaseGlyphList (at 34: count=1, gid=1, relOff=10 -> PaintGlyph at 44)
            // PaintGlyph (fmt=10, 7 bytes: fmt=10, off24=7, gid=1) -> at 51 PaintSolid (fmt=2, 5 bytes: fmt=2, palIdx=0, alpha=1.0 (0x4000))
            byte[] colr = new byte[56];
            BinaryPrimitives.WriteUInt16BigEndian(colr.AsSpan(0, 2), 1); // version = 1
            BinaryPrimitives.WriteUInt32BigEndian(colr.AsSpan(14, 4), 34); // baseGlyphListOffset
            // BaseGlyphList at 34
            BinaryPrimitives.WriteUInt32BigEndian(colr.AsSpan(34, 4), 1); // numBaseGlyphPaintRecords
            BinaryPrimitives.WriteUInt16BigEndian(colr.AsSpan(38, 2), 1); // glyphId = 1
            BinaryPrimitives.WriteUInt32BigEndian(colr.AsSpan(40, 4), 10); // paintOffset relative to 34 => 44
            // PaintGlyph at 44 (size 7 -> PaintSolid at 51, rel=7)
            colr[44] = 10;
            colr[45] = 0; colr[46] = 0; colr[47] = 7; // offset24 = 7
            BinaryPrimitives.WriteUInt16BigEndian(colr.AsSpan(48, 2), 1); // glyphId = 1
            // PaintSolid at 50? Wait: 44+1+3+2 = 50 -> adjust rel to 6
            colr[47] = 6;
            colr[50] = 2; // PaintSolid
            BinaryPrimitives.WriteUInt16BigEndian(colr.AsSpan(51, 2), 0); // paletteIndex = 0
            BinaryPrimitives.WriteInt16BigEndian(colr.AsSpan(53, 2), 0x4000); // alpha = 1.0

            tables["CPAL"] = cpal;
            tables["COLR"] = colr;
        }

        if (includeSvg)
        {
            byte[] xml = Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 100 100'><rect x='10' y='10' width='80' height='80' fill='#ff1010'/></svg>");
            byte[] docPayload = xml;
            if (gzipSvg)
            {
                using var gms = new MemoryStream();
                using (var gz = new GZipStream(gms, CompressionLevel.Fastest, leaveOpen: true)) gz.Write(xml);
                docPayload = gms.ToArray();
            }

            // SVG header (10 bytes) + docList (2 + 12 bytes) + payload
            byte[] svg = new byte[10 + 14 + docPayload.Length];
            BinaryPrimitives.WriteUInt32BigEndian(svg.AsSpan(2, 4), 10); // svgDocListOffset
            BinaryPrimitives.WriteUInt16BigEndian(svg.AsSpan(10, 2), 1); // numEntries
            BinaryPrimitives.WriteUInt16BigEndian(svg.AsSpan(12, 2), 1); // startGid = 1
            BinaryPrimitives.WriteUInt16BigEndian(svg.AsSpan(14, 2), 1); // endGid = 1
            BinaryPrimitives.WriteUInt32BigEndian(svg.AsSpan(16, 4), 14); // offset relative to docList
            BinaryPrimitives.WriteUInt32BigEndian(svg.AsSpan(20, 4), (uint)docPayload.Length);
            docPayload.CopyTo(svg.AsSpan(24));
            tables["SVG "] = svg;
        }

        return TrueTypeFontParser.Parse(AssembleSfnt(tables));
    }

    private static byte[] BuildSyntheticWoff2WithTransformedGlyf()
    {
        byte[] head = BuildHeadTable(indexToLocFormat: 0);
        byte[] hhea = BuildHheaTable(1);
        byte[] maxp = BuildMaxpTable(2);
        byte[] hmtx = BuildHmtxTable(2);
        byte[] cmap = BuildCmapFormat4('A', 1);

        // Transformed glyf stream (WOFF2 §5.1) for numGlyphs=2 (gid 0 empty, gid 1 triangle (100,100)-(900,100)-(500,800))
        // Header 36 bytes: reserved(0..2), optionFlags(2..4), numGlyphs(4..6), indexFormat(6..8), plus 7 stream sizes (8..36)
        byte[] nContours = [0, 0, 0, 1]; // gid0=0, gid1=1
        byte[] nPoints = [3]; // 3 points
        // flags: WOFF2 bit7=0 means OnCurve=1! f=124..127 encodes uint16 x, y with signs (f&1:+x, f&2:+y)
        // pt0: (100,100) f=127 (dx=+100, dy=+100); pt1: (+800, 0) f=125 (dx=+800, dy=-0); pt2: (-400, +700) f=126 (dx=-400, dy=+700)
        byte[] flags = [127, 125, 126];
        using var glMs = new MemoryStream();
        byte[] u2 = new byte[2];
        void W16(ushort v) { BinaryPrimitives.WriteUInt16BigEndian(u2, v); glMs.Write(u2); }
        W16(100); W16(100);
        W16(800); W16(0);
        W16(400); W16(700);
        glMs.WriteByte(0); // instructionSize = 0
        byte[] glyphS = glMs.ToArray();
        byte[] bboxS = new byte[4]; // 4-byte aligned bitmap ((2 + 31) >> 5) << 2 = 4

        byte[] txGlyf = new byte[36 + nContours.Length + nPoints.Length + flags.Length + glyphS.Length + bboxS.Length];
        BinaryPrimitives.WriteUInt16BigEndian(txGlyf.AsSpan(4, 2), 2); // numGlyphs
        BinaryPrimitives.WriteUInt16BigEndian(txGlyf.AsSpan(6, 2), 0); // indexFormat
        BinaryPrimitives.WriteUInt32BigEndian(txGlyf.AsSpan(8, 4), (uint)nContours.Length);
        BinaryPrimitives.WriteUInt32BigEndian(txGlyf.AsSpan(12, 4), (uint)nPoints.Length);
        BinaryPrimitives.WriteUInt32BigEndian(txGlyf.AsSpan(16, 4), (uint)flags.Length);
        BinaryPrimitives.WriteUInt32BigEndian(txGlyf.AsSpan(20, 4), (uint)glyphS.Length);
        BinaryPrimitives.WriteUInt32BigEndian(txGlyf.AsSpan(24, 4), 0u);
        BinaryPrimitives.WriteUInt32BigEndian(txGlyf.AsSpan(28, 4), (uint)bboxS.Length);
        BinaryPrimitives.WriteUInt32BigEndian(txGlyf.AsSpan(32, 4), 0u);
        int off = 36;
        nContours.CopyTo(txGlyf.AsSpan(off)); off += nContours.Length;
        nPoints.CopyTo(txGlyf.AsSpan(off)); off += nPoints.Length;
        flags.CopyTo(txGlyf.AsSpan(off)); off += flags.Length;
        glyphS.CopyTo(txGlyf.AsSpan(off)); off += glyphS.Length;
        bboxS.CopyTo(txGlyf.AsSpan(off));

        // Raw stream order: cmap(0), head(1), hhea(2), hmtx(3), maxp(4), glyf(10), loca(11)
        using var rawStream = new MemoryStream();
        rawStream.Write(cmap);
        rawStream.Write(head);
        rawStream.Write(hhea);
        rawStream.Write(hmtx);
        rawStream.Write(maxp);
        rawStream.Write(txGlyf);
        byte[] rawBytes = rawStream.ToArray();

        using var brotliMs = new MemoryStream();
        using (var br = new BrotliStream(brotliMs, CompressionLevel.Fastest, leaveOpen: true)) br.Write(rawBytes);
        byte[] compressed = brotliMs.ToArray();

        // Directory entries (known table indices, transform=0 for glyf & loca in WOFF2!)
        using var dir = new MemoryStream();
        void AddDirEntry(int knownIdx, int origLen, int? transformLen = null)
        {
            dir.WriteByte((byte)(knownIdx & 0x3F)); // transform=0 (applied for glyf & loca)
            WriteBase128(dir, (uint)origLen);
            if (transformLen.HasValue) WriteBase128(dir, (uint)transformLen.Value);
        }
        AddDirEntry(0, cmap.Length);
        AddDirEntry(1, head.Length);
        AddDirEntry(2, hhea.Length);
        AddDirEntry(3, hmtx.Length);
        AddDirEntry(4, maxp.Length);
        AddDirEntry(10, txGlyf.Length + 64, txGlyf.Length); // glyf + transformLength
        AddDirEntry(11, 6, 0); // loca (numGlyphs+1)*2 = 6, transformLength = 0

        byte[] dirBytes = dir.ToArray();
        byte[] woff2 = new byte[48 + dirBytes.Length + compressed.Length];
        "wOF2"u8.CopyTo(woff2.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32BigEndian(woff2.AsSpan(4, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt32BigEndian(woff2.AsSpan(8, 4), (uint)woff2.Length);
        BinaryPrimitives.WriteUInt16BigEndian(woff2.AsSpan(12, 2), 7); // numTables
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

    private static byte[] BuildHeadTable(short indexToLocFormat)
    {
        byte[] b = new byte[54];
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(0, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(18, 2), 1000); // unitsPerEm
        BinaryPrimitives.WriteInt16BigEndian(b.AsSpan(36, 2), 0);
        BinaryPrimitives.WriteInt16BigEndian(b.AsSpan(38, 2), 0);
        BinaryPrimitives.WriteInt16BigEndian(b.AsSpan(40, 2), 1000);
        BinaryPrimitives.WriteInt16BigEndian(b.AsSpan(42, 2), 1000);
        BinaryPrimitives.WriteInt16BigEndian(b.AsSpan(50, 2), indexToLocFormat);
        return b;
    }

    private static byte[] BuildHheaTable(ushort numberOfHMetrics)
    {
        byte[] b = new byte[36];
        BinaryPrimitives.WriteInt16BigEndian(b.AsSpan(4, 2), 800);
        BinaryPrimitives.WriteInt16BigEndian(b.AsSpan(6, 2), -200);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(34, 2), numberOfHMetrics);
        return b;
    }

    private static byte[] BuildMaxpTable(ushort numGlyphs)
    {
        byte[] b = new byte[6];
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(0, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(4, 2), numGlyphs);
        return b;
    }

    private static byte[] BuildHmtxTable(ushort numGlyphs)
    {
        byte[] b = new byte[4 + ((numGlyphs - 1) * 2)];
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(0, 2), 600);
        return b;
    }

    private static byte[] BuildCmapFormat4(char ch, ushort gid)
    {
        byte[] b = new byte[4 + 8 + 32];
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(2, 2), 1); // numTables
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(4, 2), 3); // Win
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(6, 2), 1); // Unicode BMP
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(8, 4), 12);
        // Format 4 at offset 12 (len 32)
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(12, 2), 4);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(14, 2), 32);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(18, 2), 4); // segCountX2 = 4 (2 segs)
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(26, 2), ch); // endCode[0]
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(28, 2), 0xFFFF);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(32, 2), ch); // startCode[0]
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(34, 2), 0xFFFF);
        BinaryPrimitives.WriteInt16BigEndian(b.AsSpan(36, 2), (short)(gid - ch)); // idDelta[0]
        BinaryPrimitives.WriteInt16BigEndian(b.AsSpan(38, 2), 1); // idDelta[1]
        return b;
    }

    private static byte[] BuildSimpleTriangleGlyf()
    {
        // Minimal 1-contour 3-point simple glyph with 2-byte deltas (no flags short optimization needed -> flag=0 means 2-byte signed deltas? Wait: in TT flag=1 is OnCurve, bit1/2=0 + bit4/5=0 => 2-byte signed deltas)
        using var ms = new MemoryStream();
        byte[] b2 = new byte[2];
        void W16(short v) { BinaryPrimitives.WriteInt16BigEndian(b2, v); ms.Write(b2); }
        W16(1); W16(100); W16(100); W16(900); W16(800);
        W16(2); // endPts[0]
        W16(0); // instrLen
        ms.WriteByte(1); ms.WriteByte(1); ms.WriteByte(1); // flags: OnCurve, 16-bit dx, dy
        W16(100); W16(800); W16(-400);
        W16(100); W16(0); W16(700);
        while ((ms.Position & 3) != 0) ms.WriteByte(0);
        return ms.ToArray();
    }

    private static byte[] AssembleSfnt(SortedDictionary<string, byte[]> tables)
    {
        int n = tables.Count;
        int dir = 12 + (n * 16);
        int total = dir;
        foreach (byte[] t in tables.Values) total += (t.Length + 3) & ~3;
        byte[] sfnt = new byte[total];
        BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(0, 4), 0x00010000u);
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
