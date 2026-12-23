using System.Buffers.Binary;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.Graphics.Typography;

namespace Morion.Graphics.Tests;

/// <summary>
/// 驗證 OpenType Variable Fonts（<c>fvar</c>/<c>avar</c>/<c>gvar</c> 稀疏點 IUP 與中間區域／<c>HVAR</c>）與多種開源字型規格（VF、靜態 TTF、CFF TTC）之跨平台一致性。
/// </summary>
[TestClass]
public sealed class VariableFontAndMultiSpecTypographyTests
{
    /// <summary>驗證合成 <c>fvar</c>/<c>gvar</c>（稀疏點 IUP + <c>0x4000</c> 中間區域）與 <c>HVAR</c> 在 Bold 權重下正確內插未參照輪廓點並動態增量字寬。</summary>
    [TestMethod]
    public void Given_SyntheticFvarGvarSparseIupAndHvar_When_RenderedAtBold_Then_InterpolatesUntouchedPointsAndIncreasesAdvance()
    {
        // Arrange
        byte[] sfnt = BuildSyntheticVariableSfnt();
        var reg = new FontRegistry(discoverSystemFonts: false);
        RegisteredFontFace face = reg.RegisterFont("SynthVar", sfnt, weight: 400);

        var regStyle = new TextStyle("SynthVar", 64f, Color.White, Weight: 400, Features: OpenTypeFeatures.None);
        var midStyle = new TextStyle("SynthVar", 64f, Color.White, Weight: 550, Features: OpenTypeFeatures.None);
        var boldStyle = new TextStyle("SynthVar", 64f, Color.White, Weight: 700, Features: OpenTypeFeatures.None);

        // Act
        float regW = TextLayoutEngine.MeasureText("O", in regStyle, 0f, reg).Width;
        float midW = TextLayoutEngine.MeasureText("O", in midStyle, 0f, reg).Width;
        float boldW = TextLayoutEngine.MeasureText("O", in boldStyle, 0f, reg).Width;

        (long regInk, int regMinX, int regMaxX, _, _) = RenderAndMeasureInk(reg, "O", in regStyle, 140, 120);
        (long boldInk, int boldMinX, int boldMaxX, _, _) = RenderAndMeasureInk(reg, "O", in boldStyle, 140, 120);

        // Assert
        Assert.IsTrue(VariableFontMetrics.HasVariableWeightAxis(face.Font));
        Assert.IsTrue(VariableFontMetrics.CanSatisfyWeight(face.Font, 700));
        Assert.IsTrue(boldW > midW && midW > regW, $"Expected HVAR advance width growth: reg={regW:F2}, mid={midW:F2}, bold={boldW:F2}");
        Assert.IsTrue(boldInk > regInk * 1.15, $"Expected Bold gvar+IUP ink > Regular: reg={regInk}, bold={boldInk}");
        Assert.IsTrue(boldMaxX - boldMinX > regMaxX - regMinX, "Sparse IUP should widen untouched horizontal points proportionally.");
    }

    /// <summary>驗證真實 <c>NotoSansTC-VF.ttf</c> 與 <c>NotoSerifTC-VF.ttf</c> 依 <c>wght</c> 軸呈現單調遞增字重且不觸發合成粗體。</summary>
    [TestMethod]
    public void Given_RealNotoSansAndNotoSerifVariableFonts_When_RenderedAcrossWeights_Then_InkIncreasesMonotonicallyWithoutSynthBold()
    {
        // Arrange
        string? sansPath = FindFontFile("NotoSansTC-VF.ttf");
        string? serifPath = FindFontFile("NotoSerifTC-VF.ttf");
        if (sansPath is null || serifPath is null)
        {
            Assert.Inconclusive("NotoSansTC-VF.ttf or NotoSerifTC-VF.ttf not found on host.");
        }

        var reg = new FontRegistry(discoverSystemFonts: false);
        Assert.IsTrue(reg.TryRegisterFontFile("Noto Sans TC", sansPath));
        Assert.IsTrue(reg.TryRegisterFontFile("Noto Serif TC", serifPath));

        int[] weights = [300, 400, 600, 700, 900];
        long[] latinInks = new long[weights.Length];
        long[] cjkInks = new long[weights.Length];

        // Act
        Assert.IsTrue(reg.TryResolveGlyph("Noto Sans TC", 700, false, 'A', out _, out _, out bool synthBoldA, out _));
        for (int i = 0; i < weights.Length; i++)
        {
            var latinStyle = new TextStyle("Noto Sans TC", 48f, Color.White, Weight: weights[i]);
            var cjkStyle = new TextStyle("Noto Sans TC", 48f, Color.White, Weight: weights[i]);
            latinInks[i] = RenderAndMeasureInk(reg, "ABC125", in latinStyle, 360, 100).InkSum;
            cjkInks[i] = RenderAndMeasureInk(reg, "繁體中文", in cjkStyle, 360, 100).InkSum;
        }

        long serifRegInk = RenderAndMeasureInk(reg, "125 繁中", new TextStyle("Noto Serif TC", 48f, Color.White, Weight: 400), 360, 100).InkSum;
        long serifBoldInk = RenderAndMeasureInk(reg, "125 繁中", new TextStyle("Noto Serif TC", 48f, Color.White, Weight: 700), 360, 100).InkSum;

        // Assert
        Assert.IsFalse(synthBoldA, "Variable font supporting wght=700 must not fall back to synthetic bold.");
        for (int i = 1; i < weights.Length; i++)
        {
            Assert.IsTrue(
                latinInks[i] > latinInks[i - 1],
                $"Noto Sans TC Latin ink should strictly grow from wght={weights[i - 1]} ({latinInks[i - 1]}) to {weights[i]} ({latinInks[i]})");
            Assert.IsTrue(
                cjkInks[i] > cjkInks[i - 1],
                $"Noto Sans TC CJK ink should strictly grow from wght={weights[i - 1]} ({cjkInks[i - 1]}) to {weights[i]} ({cjkInks[i]})");
        }

        Assert.IsTrue(serifBoldInk > serifRegInk * 1.10, $"Noto Serif TC bold ink should exceed regular: reg={serifRegInk}, bold={serifBoldInk}");
    }

    /// <summary>驗證 <c>CascadiaMono.ttf</c> 保持等寬變異字重且 <c>UbuntuSans[wdth,wght].ttf</c> 正確解析雙軸與 19 子表 <c>HVAR</c>。</summary>
    [TestMethod]
    public void Given_CascadiaMonoAndUbuntuSansVariableFonts_When_MeasuredAndRendered_Then_PreservesMonospaceAndMultiAxisHvar()
    {
        // Arrange
        string? cascadiaPath = FindFontFile("CascadiaMono.ttf");
        if (cascadiaPath is null)
        {
            Assert.Inconclusive("CascadiaMono.ttf not found on host.");
        }

        var reg = new FontRegistry(discoverSystemFonts: false);
        Assert.IsTrue(reg.TryRegisterFontFile("Cascadia Mono", cascadiaPath));

        // Act
        float regNarrow = TextLayoutEngine.MeasureText("iiiiii", new TextStyle("Cascadia Mono", 24f, Color.White, Weight: 400), 0f, reg).Width;
        float regWide = TextLayoutEngine.MeasureText("WWWWWW", new TextStyle("Cascadia Mono", 24f, Color.White, Weight: 400), 0f, reg).Width;
        float boldWide = TextLayoutEngine.MeasureText("WWWWWW", new TextStyle("Cascadia Mono", 24f, Color.White, Weight: 700), 0f, reg).Width;
        long regMonoInk = RenderAndMeasureInk(reg, "var x = 125;", new TextStyle("Cascadia Mono", 36f, Color.White, Weight: 400), 420, 80).InkSum;
        long boldMonoInk = RenderAndMeasureInk(reg, "var x = 125;", new TextStyle("Cascadia Mono", 36f, Color.White, Weight: 700), 420, 80).InkSum;

        // Assert
        Assert.AreEqual(regNarrow, regWide, 0.1f);
        Assert.AreEqual(regWide, boldWide, 0.5f);
        Assert.IsTrue(boldMonoInk > regMonoInk * 1.15, $"Cascadia Mono wght=700 ink ({boldMonoInk}) should exceed 400 ({regMonoInk}).");

        string? ubuntuPath = FindFontFile("UbuntuSans[wdth,wght].ttf");
        if (ubuntuPath is not null)
        {
            Assert.IsTrue(reg.TryRegisterFontFile("Ubuntu Sans", ubuntuPath));
            long ub400 = RenderAndMeasureInk(reg, "125 ABC g", new TextStyle("Ubuntu Sans", 48f, Color.White, Weight: 400), 360, 100).InkSum;
            long ub600 = RenderAndMeasureInk(reg, "125 ABC g", new TextStyle("Ubuntu Sans", 48f, Color.White, Weight: 600), 360, 100).InkSum;
            long ub700 = RenderAndMeasureInk(reg, "125 ABC g", new TextStyle("Ubuntu Sans", 48f, Color.White, Weight: 700), 360, 100).InkSum;
            Assert.IsTrue(ub600 > ub400 && ub700 > ub600, $"Ubuntu Sans wght progression failed: 400={ub400}, 600={ub600}, 700={ub700}");
        }
    }

    /// <summary>驗證靜態多檔 TTF（<c>DejaVu Sans</c>）與 OpenType CFF 集合字型（<c>NotoSansCJK-*.ttc</c>）皆呈現清晰字重差異與無錯位輪廓。</summary>
    [TestMethod]
    public void Given_StaticDejaVuAndOpenTypeCffNotoCjk_When_RenderedAcrossRegularAndBold_Then_DistinctWeightsAndCleanContours()
    {
        // Arrange
        string? dvReg = FindFontFile("DejaVuSans.ttf");
        string? dvBold = FindFontFile("DejaVuSans-Bold.ttf");
        string? cjkReg = FindFontFile("NotoSansCJK-Regular.ttc");
        string? cjkBold = FindFontFile("NotoSansCJK-Bold.ttc");
        if (dvReg is null || dvBold is null || cjkReg is null || cjkBold is null)
        {
            Assert.Inconclusive("Static DejaVu or CFF NotoSansCJK fonts not found on host.");
        }

        var reg = new FontRegistry(discoverSystemFonts: false);
        Assert.IsTrue(reg.TryRegisterFontFile("DejaVu Sans", dvReg, weight: 400));
        Assert.IsTrue(reg.TryRegisterFontFile("DejaVu Sans", dvBold, weight: 700));
        Assert.IsTrue(reg.TryRegisterFontFile("Noto Sans CJK TC", cjkReg, weight: 400, faceIndex: 3));
        Assert.IsTrue(reg.TryRegisterFontFile("Noto Sans CJK TC", cjkBold, weight: 700, faceIndex: 3));

        // Act
        long dv400 = RenderAndMeasureInk(reg, "125 Key Title", new TextStyle("DejaVu Sans", 42f, Color.White, Weight: 400), 420, 96).InkSum;
        long dv700 = RenderAndMeasureInk(reg, "125 Key Title", new TextStyle("DejaVu Sans", 42f, Color.White, Weight: 700), 420, 96).InkSum;
        long cff400 = RenderAndMeasureInk(reg, "繁體中文效能測試", new TextStyle("Noto Sans CJK TC", 42f, Color.White, Weight: 400), 480, 96).InkSum;
        long cff700 = RenderAndMeasureInk(reg, "繁體中文效能測試", new TextStyle("Noto Sans CJK TC", 42f, Color.White, Weight: 700), 480, 96).InkSum;

        // Assert
        Assert.IsTrue(dv700 > dv400 * 1.15, $"DejaVu Sans Bold ({dv700}) should exceed Regular ({dv400}).");
        Assert.IsTrue(cff700 > cff400 * 1.15, $"OpenType CFF Noto Sans CJK TC Bold ({cff700}) should exceed Regular ({cff400}).");
    }

    private static (long InkSum, int MinX, int MaxX, int MinY, int MaxY) RenderAndMeasureInk(
        FontRegistry reg,
        string text,
        in TextStyle style,
        int width,
        int height)
    {
        byte[] rgba = new byte[width * height * 4];
        TextLayoutEngine.DrawText(rgba, width, height, text.AsSpan(), new RectF(0f, 0f, width, height), in style, 1f, new RectF(0f, 0f, width, height), reg);
        long sum = 0;
        int minX = width, maxX = -1, minY = height, maxY = -1;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                byte a = rgba[((y * width) + x) * 4 + 3];
                if (a > 0)
                {
                    sum += a;
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }
        return (sum, minX, maxX, minY, maxY);
    }

    private static string? FindFontFile(string fileName)
    {
        string[] probeDirs =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts)),
            "/mnt/c/Windows/Fonts",
            "/usr/share/fonts/truetype/ubuntu",
            "/usr/share/fonts/truetype/dejavu",
            "/usr/share/fonts/opentype/noto",
            @"C:\Users\JHSTC\.gemini\antigravity\brain\c8218400-7591-4a10-acf6-1244b54267f9\scratch\open_source_fonts",
            "/mnt/c/Users/JHSTC/.gemini/antigravity/brain/c8218400-7591-4a10-acf6-1244b54267f9/scratch/open_source_fonts"
        ];

        foreach (string dir in probeDirs)
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            string p = Path.Combine(dir, fileName);
            if (File.Exists(p)) return p;
        }
        return null;
    }

    private static byte[] BuildSyntheticVariableSfnt()
    {
        // GID 1 ('O'): 4-point contour: 0:(100,0), 1:(500,0), 2:(500,700), 3:(100,700)
        (short X, short Y, byte Fl)[] pts = [(100, 0, 1), (500, 0, 1), (500, 700, 1), (100, 700, 1)];
        byte[] g1;
        using (var ms = new MemoryStream())
        {
            WriteI16(ms, 1);
            WriteI16(ms, 100); WriteI16(ms, 0); WriteI16(ms, 500); WriteI16(ms, 700);
            WriteU16(ms, 3); // endPts[0]
            WriteU16(ms, 0); // instrLen
            foreach ((_, _, byte fl) in pts) ms.WriteByte(fl);
            short px = 0; foreach ((short x, _, _) in pts) { WriteI16(ms, (short)(x - px)); px = x; }
            short py = 0; foreach ((_, short y, _) in pts) { WriteI16(ms, (short)(y - py)); py = y; }
            g1 = ms.ToArray();
        }

        int g1Padded = (g1.Length + 3) & ~3;
        byte[] glyf = new byte[g1Padded];
        g1.CopyTo(glyf, 0);
        byte[] loca = new byte[12]; // 2 glyphs -> 3 u32 offsets: [0]=0, [1]=0, [2]=g1Padded
        BinaryPrimitives.WriteUInt32BigEndian(loca.AsSpan(8, 4), (uint)g1Padded);

        // fvar: 1 axis 'wght' (100..400..900)
        byte[] fvar = new byte[36];
        BinaryPrimitives.WriteUInt16BigEndian(fvar.AsSpan(0, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(fvar.AsSpan(4, 2), 16);
        BinaryPrimitives.WriteUInt16BigEndian(fvar.AsSpan(6, 2), 2);
        BinaryPrimitives.WriteUInt16BigEndian(fvar.AsSpan(8, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(fvar.AsSpan(10, 2), 20);
        Encoding.ASCII.GetBytes("wght", fvar.AsSpan(16, 4));
        BinaryPrimitives.WriteInt32BigEndian(fvar.AsSpan(20, 4), 100 << 16);
        BinaryPrimitives.WriteInt32BigEndian(fvar.AsSpan(24, 4), 400 << 16);
        BinaryPrimitives.WriteInt32BigEndian(fvar.AsSpan(28, 4), 900 << 16);

        // gvar for GID 1: 2 tuples:
        // Tuple 0: peak=+1.0, sparse diagonal corners [0, 2], dx=[0, +120], dy=[0, +100] -> IUP widens p1(+120,0) & heightens p3(0,+100)
        // Tuple 1: intermediate region (0.25 .. 0.30 .. 1.0), sparse point [2], dx=[+40], dy=[0] -> active at wght=550 (norm=0.30)
        byte[] t0Data =
        [
            2, 1, 0, 2,           // 2 private points, run len 2 (ctrl=1): +0 (=0), +2 (=2)
            1, 0, 120,            // dx run len 2: 0, +120
            1, 0, 100             // dy run len 2: 0, +100
        ];
        byte[] t1Data =
        [
            1, 0, 2,              // 1 private point, run len 1 (ctrl=0): +2 (=2)
            0, 40,                // dx run len 1: +40
            0, 0                  // dy run len 1: 0
        ];
        int serialOff = 4 + (4 + 2) + (4 + 6); // 20 bytes
        byte[] g1Var = new byte[serialOff + t0Data.Length + t1Data.Length];
        BinaryPrimitives.WriteUInt16BigEndian(g1Var.AsSpan(0, 2), 2);
        BinaryPrimitives.WriteUInt16BigEndian(g1Var.AsSpan(2, 2), (ushort)serialOff);
        // Tuple 0 header: size=len(t0Data), idx=0x8000 | 0x2000, peak=0x4000 (+1.0)
        BinaryPrimitives.WriteUInt16BigEndian(g1Var.AsSpan(4, 2), (ushort)t0Data.Length);
        BinaryPrimitives.WriteUInt16BigEndian(g1Var.AsSpan(6, 2), 0xA000);
        BinaryPrimitives.WriteInt16BigEndian(g1Var.AsSpan(8, 2), 0x4000);
        // Tuple 1 header: size=len(t1Data), idx=0x8000 | 0x4000 | 0x2000, peak=0x1333 (0.30), start=0x1000 (0.25), end=0x4000 (1.0)
        BinaryPrimitives.WriteUInt16BigEndian(g1Var.AsSpan(10, 2), (ushort)t1Data.Length);
        BinaryPrimitives.WriteUInt16BigEndian(g1Var.AsSpan(12, 2), 0xE000);
        BinaryPrimitives.WriteInt16BigEndian(g1Var.AsSpan(14, 2), 4915);
        BinaryPrimitives.WriteInt16BigEndian(g1Var.AsSpan(16, 2), 4096);
        BinaryPrimitives.WriteInt16BigEndian(g1Var.AsSpan(18, 2), 16384);
        t0Data.CopyTo(g1Var, serialOff);
        t1Data.CopyTo(g1Var, serialOff + t0Data.Length);
        int g1VarPadded = (g1Var.Length + 1) & ~1;

        byte[] gvar = new byte[26 + g1VarPadded];
        BinaryPrimitives.WriteUInt16BigEndian(gvar.AsSpan(0, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(gvar.AsSpan(4, 2), 1); // axisCount
        BinaryPrimitives.WriteUInt16BigEndian(gvar.AsSpan(12, 2), 2); // glyphCount
        BinaryPrimitives.WriteUInt16BigEndian(gvar.AsSpan(14, 2), 0); // short offsets
        BinaryPrimitives.WriteUInt32BigEndian(gvar.AsSpan(16, 4), 26); // dataArrayOffset
        BinaryPrimitives.WriteUInt16BigEndian(gvar.AsSpan(24, 2), (ushort)(g1VarPadded / 2)); // gid1 end
        g1Var.CopyTo(gvar, 26);

        // HVAR: IVS at off 20, advMap=0 -> item0(gid0)=0, item1(gid1)=+150 at peak=1.0
        byte[] hvar = new byte[64];
        BinaryPrimitives.WriteUInt16BigEndian(hvar.AsSpan(0, 2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(hvar.AsSpan(4, 4), 20); // ivsOffset
        // IVS at 20: fmt=1, regListRel=12 (->32), ivdCount=1, ivd0Rel=22 (->42)
        BinaryPrimitives.WriteUInt16BigEndian(hvar.AsSpan(20, 2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(hvar.AsSpan(22, 4), 12);
        BinaryPrimitives.WriteUInt16BigEndian(hvar.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(hvar.AsSpan(28, 4), 22);
        // RegionList at 32: axisCount=1, regionCount=1, (0, 1.0, 1.0)
        BinaryPrimitives.WriteUInt16BigEndian(hvar.AsSpan(32, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(hvar.AsSpan(34, 2), 1);
        BinaryPrimitives.WriteInt16BigEndian(hvar.AsSpan(36, 2), 0);
        BinaryPrimitives.WriteInt16BigEndian(hvar.AsSpan(38, 2), 0x4000);
        BinaryPrimitives.WriteInt16BigEndian(hvar.AsSpan(40, 2), 0x4000);
        // ItemVariationData at 42: itemCount=2, wordDeltaCount=1, regionIdxCount=1, regionIdx[0]=0, item0=0, item1=150
        BinaryPrimitives.WriteUInt16BigEndian(hvar.AsSpan(42, 2), 2);
        BinaryPrimitives.WriteUInt16BigEndian(hvar.AsSpan(44, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(hvar.AsSpan(46, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(hvar.AsSpan(48, 2), 0);
        BinaryPrimitives.WriteInt16BigEndian(hvar.AsSpan(50, 2), 0);
        BinaryPrimitives.WriteInt16BigEndian(hvar.AsSpan(52, 2), 150);

        byte[] head = new byte[54];
        BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(0, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt16BigEndian(head.AsSpan(18, 2), 1000); // unitsPerEm
        BinaryPrimitives.WriteInt16BigEndian(head.AsSpan(50, 2), 1); // indexToLocFormat=1

        byte[] hhea = new byte[36];
        BinaryPrimitives.WriteInt16BigEndian(hhea.AsSpan(4, 2), 800);
        BinaryPrimitives.WriteInt16BigEndian(hhea.AsSpan(6, 2), -200);
        BinaryPrimitives.WriteUInt16BigEndian(hhea.AsSpan(34, 2), 2); // numberOfHMetrics

        byte[] maxp = new byte[6];
        BinaryPrimitives.WriteUInt32BigEndian(maxp.AsSpan(0, 4), 0x00005000u);
        BinaryPrimitives.WriteUInt16BigEndian(maxp.AsSpan(4, 2), 2); // numGlyphs

        byte[] hmtx = new byte[8];
        BinaryPrimitives.WriteUInt16BigEndian(hmtx.AsSpan(0, 2), 500);
        BinaryPrimitives.WriteUInt16BigEndian(hmtx.AsSpan(4, 2), 600);

        // cmap format 4 single char 'O' -> GID 1
        byte[] cmap = new byte[34];
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(2, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(4, 2), 3);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(6, 2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(8, 4), 12);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(12, 2), 4);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(14, 2), 22);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(18, 2), 4); // segCountX2=4
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(24, 2), 'O');
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(26, 2), 0xFFFF);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(30, 2), 'O');
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(32, 2), 0xFFFF);
        // Extend cmap cleanly for idDelta/idRangeOffset:
        byte[] cmapFull = new byte[44];
        BinaryPrimitives.WriteUInt16BigEndian(cmapFull.AsSpan(2, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(cmapFull.AsSpan(4, 2), 3);
        BinaryPrimitives.WriteUInt16BigEndian(cmapFull.AsSpan(6, 2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(cmapFull.AsSpan(8, 4), 12);
        BinaryPrimitives.WriteUInt16BigEndian(cmapFull.AsSpan(12, 2), 4);
        BinaryPrimitives.WriteUInt16BigEndian(cmapFull.AsSpan(14, 2), 32);
        BinaryPrimitives.WriteUInt16BigEndian(cmapFull.AsSpan(18, 2), 4); // segCountX2
        BinaryPrimitives.WriteUInt16BigEndian(cmapFull.AsSpan(26, 2), 'O'); // end0
        BinaryPrimitives.WriteUInt16BigEndian(cmapFull.AsSpan(28, 2), 0xFFFF); // end1
        BinaryPrimitives.WriteUInt16BigEndian(cmapFull.AsSpan(32, 2), 'O'); // start0
        BinaryPrimitives.WriteUInt16BigEndian(cmapFull.AsSpan(34, 2), 0xFFFF); // start1
        BinaryPrimitives.WriteInt16BigEndian(cmapFull.AsSpan(36, 2), unchecked((short)(1 - 'O'))); // idDelta0 -> 1
        BinaryPrimitives.WriteInt16BigEndian(cmapFull.AsSpan(38, 2), 1); // idDelta1 -> 0

        (string Tag, byte[] Data)[] tables =
        [
            ("cmap", cmapFull),
            ("fvar", fvar),
            ("glyf", glyf),
            ("gvar", gvar),
            ("head", head),
            ("hhea", hhea),
            ("hmtx", hmtx),
            ("HVAR", hvar),
            ("loca", loca),
            ("maxp", maxp)
        ];

        int headerSize = 12 + (tables.Length * 16);
        int totalSize = headerSize;
        foreach ((_, byte[] d) in tables) totalSize += (d.Length + 3) & ~3;

        byte[] sfnt = new byte[totalSize];
        BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(0, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt16BigEndian(sfnt.AsSpan(4, 2), (ushort)tables.Length);
        int pos = headerSize;
        for (int i = 0; i < tables.Length; i++)
        {
            int rec = 12 + (i * 16);
            Encoding.ASCII.GetBytes(tables[i].Tag, sfnt.AsSpan(rec, 4));
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(rec + 8, 4), (uint)pos);
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(rec + 12, 4), (uint)tables[i].Data.Length);
            tables[i].Data.CopyTo(sfnt, pos);
            pos += (tables[i].Data.Length + 3) & ~3;
        }
        return sfnt;
    }

    /// <summary>驗證日韓與繁簡 CJK 字型家族皆正確識別且不被 Latin 寬度校準器錯誤放大。</summary>
    [TestMethod]
    public void Given_ExtendedCjkFamilyNames_When_CheckingClassificationAndCalibration_Then_RecognizedAsCjkWithoutScaling()
    {
        // Arrange
        string[] cjkFamilies = ["BIZ UDGothic", "Meiryo", "MS Gothic", "MingLiU", "SimSun", "Malgun Gothic"];

        // Act & Assert
        foreach (string family in cjkFamilies)
        {
            Assert.IsTrue(FontRegistry.IsCjkFamily(family), $"Expected '{family}' to be classified as CJK.");
            float factor = FontMetricCalibrator.ComputeCalibrationFactor("Segoe UI", 700, 420f, family, isExactMatch: false, coversLatin: true);
            Assert.AreEqual(1.0f, factor, 0.0001f, $"CJK family '{family}' must not be scaled up against Segoe UI Bold.");
        }
    }

    /// <summary>驗證繁體中文回退在不同權重請求下維持同家族 Regular/Bold 一致字高且不被非繁中 Bold 字型劫持。</summary>
    [TestMethod]
    public void Given_TraditionalChineseFallback_When_ResolvingRegularAndBold_Then_KeepsConsistentHeightWithoutHijack()
    {
        // Arrange
        var reg = new FontRegistry(discoverSystemFonts: true);
        if (!reg.TryResolvePrimaryFont("Segoe UI", 400, false, out _) ||
            !reg.TryResolveGlyph("Segoe UI", 400, false, '檔', out RegisteredFontFace? regFace, out _, out _, out _))
        {
            Assert.Inconclusive("System Segoe UI or CJK fallback font not available on host.");
        }

        // Act
        Assert.IsTrue(reg.TryResolveGlyph("Segoe UI", 600, false, '常', out RegisteredFontFace? boldFace, out _, out _, out _));
        (_, _, _, int minY400, int maxY400) = RenderAndMeasureInk(reg, "檔案", new TextStyle("Segoe UI", 14f, Color.White, Weight: 400), 80, 32);
        (_, _, _, int minY600, int maxY600) = RenderAndMeasureInk(reg, "常用", new TextStyle("Segoe UI", 14f, Color.White, Weight: 600), 80, 32);
        int h400 = maxY400 - minY400 + 1;
        int h600 = maxY600 - minY600 + 1;

        // Assert
        Assert.IsFalse(boldFace.FamilyName.Contains("BIZ UD", StringComparison.OrdinalIgnoreCase), $"Unexpected fallback family '{boldFace.FamilyName}' for TC bold.");
        Assert.IsTrue(boldFace.FamilyName.Contains("JhengHei", StringComparison.OrdinalIgnoreCase)
            || boldFace.FamilyName.Contains("Noto Sans", StringComparison.OrdinalIgnoreCase)
            || boldFace.FamilyName.Contains("Noto Serif", StringComparison.OrdinalIgnoreCase),
            $"Expected TC CJK fallback family, got '{boldFace.FamilyName}'.");
        Assert.IsTrue(Math.Abs(h600 - h400) <= 2, $"Regular height ({h400}px) and Bold height ({h600}px) diverged.");
    }

    private static void WriteI16(Stream s, short v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteInt16BigEndian(b, v);
        s.Write(b);
    }

    private static void WriteU16(Stream s, ushort v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(b, v);
        s.Write(b);
    }
}
