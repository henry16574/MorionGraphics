using System.Buffers.Binary;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics;
using Morion.Graphics.Drawing;
using Morion.Graphics.Surface;
using Morion.Graphics.Typography;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Tests;

[TestClass]
public sealed class MorionGraphicsTypographyAndQrTests
{
    private static byte[] BuildSyntheticSfntFontBytes()
    {
        var tables = new (string Tag, byte[] Data)[]
        {
            ("cmap", BuildCmapFormat4Table()),
            ("glyf", new byte[4]),
            ("head", BuildHeadTable()),
            ("hhea", BuildHheaTable()),
            ("hmtx", BuildHmtxTable()),
            ("kern", BuildKernFormat0Table()),
            ("loca", new byte[8]),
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

    private static byte[] BuildHeadTable()
    {
        byte[] head = new byte[54];
        BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(0, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(18, 2), 0);
        BinaryPrimitives.WriteUInt16BigEndian(head.AsSpan(18, 2), 1000);
        BinaryPrimitives.WriteInt16BigEndian(head.AsSpan(40, 2), 800);
        BinaryPrimitives.WriteInt16BigEndian(head.AsSpan(42, 2), 800);
        BinaryPrimitives.WriteInt16BigEndian(head.AsSpan(50, 2), 0);
        return head;
    }

    private static byte[] BuildHheaTable()
    {
        byte[] hhea = new byte[36];
        BinaryPrimitives.WriteUInt32BigEndian(hhea.AsSpan(0, 4), 0x00010000u);
        BinaryPrimitives.WriteInt16BigEndian(hhea.AsSpan(4, 2), 800);
        BinaryPrimitives.WriteInt16BigEndian(hhea.AsSpan(6, 2), -200);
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
        BinaryPrimitives.WriteUInt16BigEndian(hmtx.AsSpan(0, 2), 500);
        BinaryPrimitives.WriteUInt16BigEndian(hmtx.AsSpan(4, 2), 600);
        BinaryPrimitives.WriteInt16BigEndian(hmtx.AsSpan(6, 2), 20);
        BinaryPrimitives.WriteUInt16BigEndian(hmtx.AsSpan(8, 2), 600);
        BinaryPrimitives.WriteInt16BigEndian(hmtx.AsSpan(10, 2), 10);
        return hmtx;
    }

    private static byte[] BuildCmapFormat4Table()
    {
        // Header (4) + 1 encoding record (8) + Format 4 subtable (3 segments * 8 + 16 = 40)
        byte[] cmap = new byte[52];
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(2, 2), 1);    // numTables
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(4, 2), 3);    // platform Windows
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(6, 2), 1);    // encoding Unicode BMP
        BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(8, 4), 12);   // subtable offset

        int sub = 12;
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(sub, 2), 4);       // format 4
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(sub + 2, 2), 40); // length
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(sub + 6, 2), 6);  // segCountX2 (3 segments)

        // EndCodes: 'A'(65), 'V'(86), 0xFFFF
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(sub + 14, 2), 65);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(sub + 16, 2), 86);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(sub + 18, 2), 0xFFFF);

        // StartCodes: 'A'(65), 'V'(86), 0xFFFF (at sub + 22)
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(sub + 22, 2), 65);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(sub + 24, 2), 86);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(sub + 26, 2), 0xFFFF);

        // IdDeltas (at sub + 28): 65 -> 1 (-64), 86 -> 2 (-84), 0xFFFF -> 0 (1)
        BinaryPrimitives.WriteInt16BigEndian(cmap.AsSpan(sub + 28, 2), -64);
        BinaryPrimitives.WriteInt16BigEndian(cmap.AsSpan(sub + 30, 2), -84);
        BinaryPrimitives.WriteInt16BigEndian(cmap.AsSpan(sub + 32, 2), 1);
        return cmap;
    }

    private static byte[] BuildKernFormat0Table()
    {
        // Header (4) + subtable header (6) + format 0 header (8) + 1 pair (6) = 24 bytes
        byte[] kern = new byte[24];
        BinaryPrimitives.WriteUInt16BigEndian(kern.AsSpan(2, 2), 1);    // nTables = 1
        BinaryPrimitives.WriteUInt16BigEndian(kern.AsSpan(6, 2), 20);   // subtable length
        BinaryPrimitives.WriteUInt16BigEndian(kern.AsSpan(8, 2), 0x0001); // format 0 + horizontal coverage
        BinaryPrimitives.WriteUInt16BigEndian(kern.AsSpan(10, 2), 1);   // nPairs = 1
        BinaryPrimitives.WriteUInt16BigEndian(kern.AsSpan(18, 2), 1);   // left GID 1 ('A')
        BinaryPrimitives.WriteUInt16BigEndian(kern.AsSpan(20, 2), 2);   // right GID 2 ('V')
        BinaryPrimitives.WriteInt16BigEndian(kern.AsSpan(22, 2), -80);  // kerning delta
        return kern;
    }

    /// <summary>
    /// 測試 BiDiShapingEngine.ContainsRtlCharacters 遇到阿拉伯文或希伯來文字元時應回傳 true
    /// </summary>
    [TestMethod]
    public void Given_ArabicString_When_ContainsRtlCharacters_Then_ReturnsTrue()
    {
        // Arrange
        const string sample = "Hello \u0645\u0631\u062D\u0628\u0627";

        // Act
        bool hasRtl = BiDiShapingEngine.ContainsRtlCharacters(sample);

        // Assert
        Assert.IsTrue(hasRtl);
    }

    /// <summary>
    /// 測試 BiDiShapingEngine.ResolveBaseDirection 在 Auto 模式下遇到起始為由右至左字元時應解析為 RightToLeft
    /// </summary>
    [TestMethod]
    public void Given_AutoHintWithRtlText_When_ResolveBaseDirection_Then_ReturnsRightToLeft()
    {
        // Arrange
        const string text = "\u05E9\u05DC\u05D5\u05DD World";

        // Act
        TextDirection dir = BiDiShapingEngine.ResolveBaseDirection(text, TextDirection.Auto);

        // Assert
        Assert.AreEqual(TextDirection.RightToLeft, dir);
    }

    /// <summary>
    /// 測試 BiDiShapingEngine.ResolveBaseDirection 在指定 Explicit LeftToRight 提示時應優先尊重指定方向
    /// </summary>
    [TestMethod]
    public void Given_ExplicitLtrHint_When_ResolveBaseDirection_Then_ReturnsLeftToRight()
    {
        // Arrange
        const string text = "\u05E9\u05DC\u05D5\u05DD";

        // Act
        TextDirection dir = BiDiShapingEngine.ResolveBaseDirection(text, TextDirection.LeftToRight);

        // Assert
        Assert.AreEqual(TextDirection.LeftToRight, dir);
    }

    /// <summary>
    /// 測試 BiDiShapingEngine.ApplyLatinLigatures 在字型支援連字碼點時應將 fi 與 ffi 合併為標準連字字元
    /// </summary>
    [TestMethod]
    public void Given_SupportedLigatures_When_ApplyLatinLigatures_Then_SubstitutesStandardLigatureGlyphs()
    {
        // Arrange
        const string text = "office file";

        // Act
        string shaped = BiDiShapingEngine.ApplyLatinLigatures(text, cp => cp is 0xFB03 or 0xFB01);

        // Assert
        Assert.AreEqual("o\uFB03ce \uFB01le", shaped);
    }

    /// <summary>
    /// 測試 BiDiShapingEngine.ShapeArabic 處理阿拉伯文 Lam + Alef 組合時應執行強制連字並呈現上下文形態
    /// </summary>
    [TestMethod]
    public void Given_ArabicLamAlefSequence_When_ShapeArabic_Then_ShapesLamAlefLigature()
    {
        // Arrange
        const string text = "\u0633\u0644\u0627\u0645"; // Seen + Lam + Alef + Meem

        // Act
        string shaped = BiDiShapingEngine.ShapeArabic(text);

        // Assert
        Assert.AreEqual(3, shaped.Length);
        Assert.IsTrue(shaped[1] is '\uFEFB' or '\uFEFC');
    }

    /// <summary>
    /// 測試 BiDiShapingEngine.ReorderVisualLine 在 RTL 基底方向下應反轉視覺順序並鏡像括號字元
    /// </summary>
    [TestMethod]
    public void Given_RtlLineWithParentheses_When_ReorderVisualLine_Then_MirrorsBracketsAndReordersRuns()
    {
        // Arrange
        const string text = "(\u0633\u0644)";

        // Act
        string visual = BiDiShapingEngine.ReorderVisualLine(text, TextDirection.RightToLeft);

        // Assert
        Assert.IsTrue(visual.Contains('(', StringComparison.Ordinal) && visual.Contains(')', StringComparison.Ordinal));
        Assert.AreEqual('(', visual[0]);
    }

    /// <summary>
    /// 測試 OpenTypeFeatureTable 啟用 TabularNumbers 旗標時應依 tnum 規則替換為等寬數字字形識別碼
    /// </summary>
    [TestMethod]
    public void Given_TabularNumbersFeature_When_ApplyFeatureChain_Then_AppliesTnumSubstitution()
    {
        // Arrange
        var table = new OpenTypeFeatureTable(
            new Dictionary<string, Dictionary<ushort, ushort>> { ["tnum"] = new() { [10] = 110 } },
            new Dictionary<uint, (short, short)>());

        // Act
        ushort result = table.ApplyFeatureChain(10, OpenTypeFeatures.TabularNumbers);

        // Assert
        Assert.AreEqual((ushort)110, result);
    }

    /// <summary>
    /// 測試 OpenTypeFeatureTable 啟用 OldstyleFigures 旗標時應依 onum 規則替換為舊式數字字形
    /// </summary>
    [TestMethod]
    public void Given_OldstyleFiguresFeature_When_ApplyFeatureChain_Then_AppliesOnumSubstitution()
    {
        // Arrange
        var table = new OpenTypeFeatureTable(
            new Dictionary<string, Dictionary<ushort, ushort>> { ["onum"] = new() { [11] = 211 } },
            new Dictionary<uint, (short, short)>());

        // Act
        ushort result = table.ApplyFeatureChain(11, OpenTypeFeatures.OldstyleFigures);

        // Assert
        Assert.AreEqual((ushort)211, result);
    }

    /// <summary>
    /// 測試 OpenTypeFeatureTable 啟用 SlashedZero 旗標時應依 zero 規則替換為斜線零字形
    /// </summary>
    [TestMethod]
    public void Given_SlashedZeroFeature_When_ApplyFeatureChain_Then_AppliesZeroSubstitution()
    {
        // Arrange
        var table = new OpenTypeFeatureTable(
            new Dictionary<string, Dictionary<ushort, ushort>> { ["zero"] = new() { [12] = 312 } },
            new Dictionary<uint, (short, short)>());

        // Act
        ushort result = table.ApplyFeatureChain(12, OpenTypeFeatures.SlashedZero);

        // Assert
        Assert.AreEqual((ushort)312, result);
    }

    /// <summary>
    /// 測試 OpenTypeFeatureTable 啟用 SmallCaps 旗標時應依 smcp 規則替換為小型大寫字形
    /// </summary>
    [TestMethod]
    public void Given_SmallCapsFeature_When_ApplyFeatureChain_Then_AppliesSmcpSubstitution()
    {
        // Arrange
        var table = new OpenTypeFeatureTable(
            new Dictionary<string, Dictionary<ushort, ushort>> { ["smcp"] = new() { [13] = 413 } },
            new Dictionary<uint, (short, short)>());

        // Act
        ushort result = table.ApplyFeatureChain(13, OpenTypeFeatures.SmallCaps);

        // Assert
        Assert.AreEqual((ushort)413, result);
    }

    /// <summary>
    /// 測試 OpenTypeFeatureTable 查詢 GPOS Mark-to-Base 錨點偏移時應回傳精確設計單位位移
    /// </summary>
    [TestMethod]
    public void Given_GposMarkAnchor_When_TryGetMarkOffset_Then_ReturnsDesignUnitDelta()
    {
        // Arrange
        uint key = (1u << 16) | 50u;
        var table = new OpenTypeFeatureTable(
            new Dictionary<string, Dictionary<ushort, ushort>>(),
            new Dictionary<uint, (short, short)> { [key] = (45, 180) });

        // Act
        bool found = table.TryGetMarkOffset(1, 50, out short dx, out short dy);

        // Assert
        Assert.IsTrue(found);
        Assert.AreEqual((short)45, dx);
        Assert.AreEqual((short)180, dy);
    }

    /// <summary>
    /// 測試 TrueTypeFontParser 解析合成 SFNT 二進位字型時應正確擷取字距配對與量測字串寬度
    /// </summary>
    [TestMethod]
    public void Given_SyntheticSfntWithCmapAndKern_When_ParseAndMeasureText_Then_AppliesKerningAdjustment()
    {
        // Arrange
        byte[] fontBytes = BuildSyntheticSfntFontBytes();

        // Act
        ParsedFont font = TrueTypeFontParser.Parse(fontBytes);
        SizeF measured = font.MeasureText("AV", 20f);

        // Assert
        Assert.AreEqual((ushort)1, font.GetGlyphId('A'));
        Assert.AreEqual((ushort)2, font.GetGlyphId('V'));
        Assert.AreEqual(-80, font.GetKerningAdjustment1000(1, 2));
        Assert.AreEqual(22.4f, measured.Width, 0.05f); // (600 + 600 - 80) / 1000 * 20
    }

    /// <summary>
    /// 測試 TrueTypeFontParser.TryParse 遇到過短損毀位元組時應安全回傳 false
    /// </summary>
    [TestMethod]
    public void Given_TruncatedFontBytes_When_TryParse_Then_ReturnsFalse()
    {
        // Arrange
        byte[] truncated = [0x00, 0x01, 0x00, 0x00];

        // Act
        bool parsed = TrueTypeFontParser.TryParse(truncated, 0, out ParsedFont? font);

        // Assert
        Assert.IsFalse(parsed);
        Assert.IsNull(font);
    }

    /// <summary>
    /// 測試 TrueTypeFontParser.Parse 傳入 null 時應拋出 ArgumentNullException
    /// </summary>
    [TestMethod]
    public void Given_NullFontBytes_When_Parse_Then_ThrowsArgumentNullException()
    {
        // Arrange
        byte[]? fontBytes = null;

        // Act
        Action act = () => TrueTypeFontParser.Parse(fontBytes!);

        // Assert
        Assert.ThrowsException<ArgumentNullException>(act);
    }

    /// <summary>
    /// 測試 QrCodeEncoder 使用 Low 容錯等級編碼時應產生含三角落定位點之合法矩陣
    /// </summary>
    [TestMethod]
    public void Given_LowErrorCorrectionLevel_When_QrCodeEncoderEncode_Then_ProducesValidVersionMatrix()
    {
        // Arrange
        const string payload = "https://morion.graphics/test";

        // Act
        QrCodeMatrix qr = QrCodeEncoder.Encode(payload, QrErrorCorrectionLevel.Low);

        // Assert
        Assert.AreEqual(17 + (4 * qr.Version), qr.Size);
        Assert.IsTrue(qr.GetModule(0, 0));
    }

    /// <summary>
    /// 測試 QrCodeEncoder 使用 Medium 容錯等級編碼時應產生合法矩陣
    /// </summary>
    [TestMethod]
    public void Given_MediumErrorCorrectionLevel_When_QrCodeEncoderEncode_Then_ProducesValidVersionMatrix()
    {
        // Arrange
        const string payload = "MORION-MEDIUM";

        // Act
        QrCodeMatrix qr = QrCodeEncoder.Encode(payload, QrErrorCorrectionLevel.Medium);

        // Assert
        Assert.AreEqual(17 + (4 * qr.Version), qr.Size);
        Assert.IsTrue(qr.GetModule(0, 0));
    }

    /// <summary>
    /// 測試 QrCodeEncoder 使用 Quartile 容錯等級編碼時應產生合法矩陣
    /// </summary>
    [TestMethod]
    public void Given_QuartileErrorCorrectionLevel_When_QrCodeEncoderEncode_Then_ProducesValidVersionMatrix()
    {
        // Arrange
        const string payload = "MORION-QUARTILE";

        // Act
        QrCodeMatrix qr = QrCodeEncoder.Encode(payload, QrErrorCorrectionLevel.Quartile);

        // Assert
        Assert.AreEqual(17 + (4 * qr.Version), qr.Size);
        Assert.IsTrue(qr.GetModule(0, 0));
    }

    /// <summary>
    /// 測試 QrCodeEncoder 使用 High 容錯等級編碼時應產生合法矩陣
    /// </summary>
    [TestMethod]
    public void Given_HighErrorCorrectionLevel_When_QrCodeEncoderEncode_Then_ProducesValidVersionMatrix()
    {
        // Arrange
        const string payload = "MORION-HIGH";

        // Act
        QrCodeMatrix qr = QrCodeEncoder.Encode(payload, QrErrorCorrectionLevel.High);

        // Assert
        Assert.AreEqual(17 + (4 * qr.Version), qr.Size);
        Assert.IsTrue(qr.GetModule(0, 0));
    }

    /// <summary>
    /// 測試 QrCodeEncoder 傳入未定義容錯等級列舉值時應拋出 ArgumentOutOfRangeException
    /// </summary>
    [TestMethod]
    public void Given_InvalidErrorCorrectionLevel_When_QrCodeEncoderEncode_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        const QrErrorCorrectionLevel invalidLevel = (QrErrorCorrectionLevel)99;

        // Act
        Action act = () => QrCodeEncoder.Encode("abc", invalidLevel);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>
    /// 測試 QrCodeEncoder 傳入超出 Version 10 最大容量字串時應拋出 ArgumentException
    /// </summary>
    [TestMethod]
    public void Given_OversizedPayload_When_QrCodeEncoderEncode_Then_ThrowsArgumentException()
    {
        // Arrange
        string oversized = new('X', 2000);

        // Act
        Action act = () => QrCodeEncoder.Encode(oversized, QrErrorCorrectionLevel.High);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>
    /// 測試 FrameCanvas.DrawQrCode 渲染至 GraphicsSurface 時應產出深淺模組像素
    /// </summary>
    [TestMethod]
    public void Given_SoftwareSurface_When_DrawQrCode_Then_RendersDarkAndLightModules()
    {
        // Arrange
        using GraphicsSurface surface = GraphicsSurface.CreateSoftware(64, 64);
        QrCodeMatrix matrix = QrCodeEncoder.Encode("MORION", QrErrorCorrectionLevel.Medium);
        byte[] rgba = new byte[64 * 64 * 4];

        // Act
        using (FrameCanvas frame = surface.BeginFrame())
        {
            frame.Clear(Color.White);
            frame.DrawQrCode(matrix, new RectF(8f, 8f, 48f, 48f), Color.Black, Color.White, 2);
        }
        surface.TryCopyRgba(rgba);

        // Assert
        bool hasDark = false;
        bool hasLight = false;
        for (int i = 0; i < rgba.Length; i += 4)
        {
            if (rgba[i] == 0) hasDark = true;
            else if (rgba[i] == 255) hasLight = true;
        }
        Assert.IsTrue(hasDark && hasLight);
    }
}
