using System.Globalization;
using System.IO.Compression;
using System.Text;
using Morion.Graphics.Typography;

namespace Morion.Graphics.Documents;

/// <summary>建構 PDF Type0 / CIDFontType2 / FontDescriptor / ToUnicode / FontFile2 內嵌字型物件組。</summary>
internal sealed record PdfEmbeddedFontArtifacts(
    string SubsetFontName,
    string WidthsArray,
    byte[] ToUnicodeCMapBytes,
    byte[] SubsetTtfBytes,
    byte[] CompressedFontFile2Bytes,
    int Ascent1000,
    int Descent1000,
    int CapHeight1000,
    int StemV,
    double ItalicAngle,
    uint Flags,
    int BBoxXMin1000,
    int BBoxYMin1000,
    int BBoxXMax1000,
    int BBoxYMax1000,
    bool IsCffOpenType = false)
{
    public string BuildType0FontDict(int cidFontObjId, int toUnicodeObjId) =>
        string.Create(CultureInfo.InvariantCulture,
            $"<< /Type /Font /Subtype /Type0 /BaseFont /{SubsetFontName} /Encoding /Identity-H /DescendantFonts [ {cidFontObjId} 0 R ] /ToUnicode {toUnicodeObjId} 0 R >>");

    public string BuildCidFontDict(int fontDescriptorObjId) =>
        IsCffOpenType
            ? string.Create(CultureInfo.InvariantCulture,
                $"<< /Type /Font /Subtype /CIDFontType0 /BaseFont /{SubsetFontName} /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> /FontDescriptor {fontDescriptorObjId} 0 R /DW 1000 /W {WidthsArray} >>")
            : string.Create(CultureInfo.InvariantCulture,
                $"<< /Type /Font /Subtype /CIDFontType2 /BaseFont /{SubsetFontName} /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> /FontDescriptor {fontDescriptorObjId} 0 R /CIDToGIDMap /Identity /DW 1000 /W {WidthsArray} >>");

    public string BuildFontDescriptorDict(int fontFileObjId) =>
        IsCffOpenType
            ? string.Create(CultureInfo.InvariantCulture,
                $"<< /Type /FontDescriptor /FontName /{SubsetFontName} /Flags {Flags} /FontBBox [{BBoxXMin1000} {BBoxYMin1000} {BBoxXMax1000} {BBoxYMax1000}] /ItalicAngle {ItalicAngle.ToString("0.##", CultureInfo.InvariantCulture)} /Ascent {Ascent1000} /Descent {Descent1000} /CapHeight {CapHeight1000} /StemV {StemV} /FontFile3 {fontFileObjId} 0 R >>")
            : string.Create(CultureInfo.InvariantCulture,
                $"<< /Type /FontDescriptor /FontName /{SubsetFontName} /Flags {Flags} /FontBBox [{BBoxXMin1000} {BBoxYMin1000} {BBoxXMax1000} {BBoxYMax1000}] /ItalicAngle {ItalicAngle.ToString("0.##", CultureInfo.InvariantCulture)} /Ascent {Ascent1000} /Descent {Descent1000} /CapHeight {CapHeight1000} /StemV {StemV} /FontFile2 {fontFileObjId} 0 R >>");

    public string BuildFontFile2StreamDict() =>
        IsCffOpenType
            ? string.Create(CultureInfo.InvariantCulture,
                $"<< /Subtype /CIDFontType0C /Filter /FlateDecode /Length {CompressedFontFile2Bytes.Length} >>")
            : string.Create(CultureInfo.InvariantCulture,
                $"<< /Filter /FlateDecode /Length {CompressedFontFile2Bytes.Length} /Length1 {SubsetTtfBytes.Length} >>");
}

/// <summary>管理 PDF 內嵌 TrueType/CFF 子集字型探索、漸進 GID 編碼與 ToUnicode CMap 生成（支援完整 CJK 與 Unicode）。</summary>
internal sealed class PdfEmbeddedFontManager
{
    private static readonly Lazy<ParsedFont?> CachedSystemCjkFont = new(LoadSystemCjkFontCore, isThreadSafe: true);

    private List<ushort>? _orderedOldGids;
    private Dictionary<ushort, ushort>? _oldGidToSubsetGid;
    private Dictionary<int, ushort>? _codePointToSubsetGid;
    private Dictionary<ushort, int>? _subsetGidToCodePoint; [System.Diagnostics.CodeAnalysis.MemberNotNull(nameof(_orderedOldGids), nameof(_oldGidToSubsetGid), nameof(_codePointToSubsetGid), nameof(_subsetGidToCodePoint))] private void EnsureTables() { _orderedOldGids ??= [0]; _oldGidToSubsetGid ??= new() { [0] = 0 }; _codePointToSubsetGid ??= []; _subsetGidToCodePoint ??= []; }

    private PdfEmbeddedFontManager(ParsedFont? font) => Font = font;

    public ParsedFont? Font { get; }
    public bool HasEmbeddedFont => Font is not null;
    public bool HasUsedGlyphs => _orderedOldGids is { Count: > 1 };
    public int UsedGlyphCount => _orderedOldGids?.Count ?? 1;

    public static PdfEmbeddedFontManager Create(byte[]? explicitFontBytes = null, bool autoDiscoverSystemFont = true, int faceIndex = 0)
    {
        if (explicitFontBytes is { Length: > 0 })
        {
            ParsedFont? parsed = TrueTypeFontParser.TryParse(explicitFontBytes, faceIndex, out ParsedFont? p) ? p : null;
            if (parsed is not null && parsed.IsCffOpenType && !parsed.TryGetTableSpan("CFF ", out _))
                parsed = null;
            return new PdfEmbeddedFontManager(parsed);
        }
        return new PdfEmbeddedFontManager(autoDiscoverSystemFont ? CachedSystemCjkFont.Value : null);
    }

    public static PdfEmbeddedFontManager FromParsedFont(ParsedFont? font)
    {
        if (font is not null && font.IsCffOpenType && !font.TryGetTableSpan("CFF ", out _))
            font = null;
        return new(font);
    }

    public ushort RegisterCodePoint(int codePoint)
    {
        if (Font is null) return 0; EnsureTables();
        if (_codePointToSubsetGid.TryGetValue(codePoint, out ushort existing)) return existing;
        ushort oldGid = Font.GetGlyphId(codePoint);
        ushort mappedGid = RegisterDirectGlyph(oldGid, codePoint);
        _codePointToSubsetGid[codePoint] = mappedGid;
        return mappedGid;
    }

    public ushort RegisterDirectGlyph(ushort oldGid, int sourceCodePoint)
    {
        if (Font is null) return 0; EnsureTables();
        if (!_oldGidToSubsetGid.TryGetValue(oldGid, out ushort subsetGid))
        {
            subsetGid = Font.IsCffOpenType ? oldGid : (ushort)_orderedOldGids.Count;
            _orderedOldGids.Add(oldGid);
            _oldGidToSubsetGid[oldGid] = subsetGid;
        }
        if (subsetGid != 0 && sourceCodePoint > 0)
        {
            if (!_subsetGidToCodePoint.ContainsKey(subsetGid))
                _subsetGidToCodePoint[subsetGid] = sourceCodePoint;
            _codePointToSubsetGid.TryAdd(sourceCodePoint, subsetGid);
        }
        return subsetGid;
    }

    public string BuildPdfTextShowOperator(
        string text,
        bool enableKerning = true,
        OpenTypeFeatures openTypeFeatures = OpenTypeFeatures.None,
        bool enableLigatures = false)
    {
        if (Font is null || string.IsNullOrEmpty(text)) return "<> Tj";

        var runes = new List<int>(text.Length);
        foreach (Rune rune in text.EnumerateRunes())
            if (rune.Value >= 0x20) runes.Add(rune.Value);
        if (runes.Count == 0) return "<> Tj";

        var rawGids = new ushort[runes.Count];
        for (int i = 0; i < runes.Count; i++) rawGids[i] = Font.GetGlyphId(runes[i]);

        ushort[] oldGids;
        if (Font.FeatureTable.HasAnyMultipleSubstitutions || Font.FeatureTable.HasAnyLigatureSubstitutions)
        {
            List<SubstitutedGlyphEntry> seq = Font.FeatureTable.ApplySequenceSubstitutions(runes, rawGids, openTypeFeatures, enableLigatures);
            runes = new List<int>(seq.Count);
            oldGids = new ushort[seq.Count];
            for (int i = 0; i < seq.Count; i++) { runes.Add(seq[i].SourceCodePoint); oldGids[i] = seq[i].GlyphId; }
        }
        else
        {
            oldGids = new ushort[runes.Count];
            for (int i = 0; i < runes.Count; i++)
                oldGids[i] = openTypeFeatures != OpenTypeFeatures.None ? Font.FeatureTable.ApplyFeatureChain(rawGids[i], openTypeFeatures) : rawGids[i];
        }

        if (!enableKerning || !Font.HasKerningPairs || runes.Count <= 1)
        {
            var plainSb = new StringBuilder(runes.Count * 4 + 5);
            plainSb.Append('<');
            for (int i = 0; i < runes.Count; i++)
                plainSb.Append(RegisterDirectGlyph(oldGids[i], runes[i]).ToString("X4", CultureInfo.InvariantCulture));
            plainSb.Append("> Tj");
            return plainSb.ToString();
        }

        var adjustments = new int[runes.Count - 1];
        bool anyKern = false;
        for (int i = 0; i < runes.Count - 1; i++)
        {
            int adj = Font.GetKerningAdjustment1000(oldGids[i], oldGids[i + 1]);
            adjustments[i] = adj;
            if (adj != 0) anyKern = true;
        }

        if (!anyKern)
        {
            var plainSb = new StringBuilder(runes.Count * 4 + 5);
            plainSb.Append('<');
            for (int i = 0; i < runes.Count; i++)
                plainSb.Append(RegisterDirectGlyph(oldGids[i], runes[i]).ToString("X4", CultureInfo.InvariantCulture));
            plainSb.Append("> Tj");
            return plainSb.ToString();
        }

        var sb = new StringBuilder(runes.Count * 8);
        sb.Append("[ <");
        for (int i = 0; i < runes.Count; i++)
        {
            sb.Append(RegisterDirectGlyph(oldGids[i], runes[i]).ToString("X4", CultureInfo.InvariantCulture));
            if (i < adjustments.Length && adjustments[i] != 0)
                sb.Append(CultureInfo.InvariantCulture, $"> {-adjustments[i]} <");
        }
        sb.Append("> ] TJ");
        return sb.ToString();
    }

    public PdfEmbeddedFontArtifacts BuildEmbeddedFontArtifacts()
    {
        if (Font is null) throw new InvalidOperationException("No embedded font is loaded."); EnsureTables();

        if (Font.IsCffOpenType && !Font.TryGetTableSpan("CFF ", out _))
            throw new NotSupportedException("CFF2 OpenType fonts without a 'CFF ' table are not supported for PDF subsetting.");

        if (Font.IsCffOpenType && Font.TryGetTableSpan("CFF ", out ReadOnlySpan<byte> cffSpan) && !cffSpan.IsEmpty)
        {
            byte[] cffBytes = cffSpan.ToArray();
            string escapedPsName = EscapePdfName(Font.PostScriptName);
            return new PdfEmbeddedFontArtifacts(
                escapedPsName, BuildCffWidthsArray(Font, _orderedOldGids), BuildSubsetToUnicodeCMap(_subsetGidToCodePoint),
                cffBytes, CompressZlib(cffBytes), Font.Ascent1000, Font.Descent1000, Font.CapHeight1000,
                Font.StemV, Font.ItalicAngle, Font.Flags, Font.BBoxXMin1000, Font.BBoxYMin1000, Font.BBoxXMax1000, Font.BBoxYMax1000, true);
        }

        TrueTypeSubsetResult subset = TrueTypeFontSubsetter.CreateSubsetWithGlyphOrder(Font, _orderedOldGids, _codePointToSubsetGid);
        string subsetFontName = EscapePdfName(ComputeDeterministicSubsetTag(Font.PostScriptName, subset.NewGidToOldGid) + "+" + Font.PostScriptName);
        return new PdfEmbeddedFontArtifacts(
            subsetFontName, BuildWidthsArray(subset), BuildSubsetToUnicodeCMap(_subsetGidToCodePoint),
            subset.FontBytes, CompressZlib(subset.FontBytes), Font.Ascent1000, Font.Descent1000, Font.CapHeight1000,
            Font.StemV, Font.ItalicAngle, Font.Flags, Font.BBoxXMin1000, Font.BBoxYMin1000, Font.BBoxXMax1000, Font.BBoxYMax1000, false);
    }

    internal static string EscapePdfName(string name)
    {
        if (string.IsNullOrEmpty(name)) return "MorionFont";
        var sb = new StringBuilder(name.Length);
        foreach (byte b in Encoding.UTF8.GetBytes(name))
        {
            bool needsEscape = b < 0x21 || b > 0x7E || b is (byte)'#' or (byte)'(' or (byte)')' or
                               (byte)'<' or (byte)'>' or (byte)'[' or (byte)']' or (byte)'{' or
                               (byte)'}' or (byte)'/' or (byte)'%';
            if (needsEscape)
                sb.Append('#').Append(b.ToString("X2", CultureInfo.InvariantCulture));
            else
                sb.Append((char)b);
        }
        return sb.Length > 0 ? sb.ToString() : "MorionFont";
    }

    private static string BuildCffWidthsArray(ParsedFont font, List<ushort> usedOldGids)
    {
        var sorted = new List<ushort>(usedOldGids.Distinct());
        sorted.Sort();
        var sb = new StringBuilder(sorted.Count * 10 + 8);
        sb.Append('[');
        foreach (ushort gid in sorted)
            sb.Append(CultureInfo.InvariantCulture, $" {gid} [ {font.GetAdvanceWidth1000(gid)} ]");
        sb.Append(" ]");
        return sb.ToString();
    }

    private static string BuildWidthsArray(TrueTypeSubsetResult subset)
    {
        var sb = new StringBuilder(subset.NewGidToOldGid.Count * 6 + 16);
        sb.Append("[ 0 [");
        for (int newGid = 0; newGid < subset.NewGidToOldGid.Count; newGid++)
        {
            int w = subset.NewGidToAdvanceWidth1000.TryGetValue((ushort)newGid, out int width) ? width : 1000;
            sb.Append(' ').Append(w.ToString(CultureInfo.InvariantCulture));
        }
        sb.Append(" ] ]");
        return sb.ToString();
    }

    private static byte[] BuildSubsetToUnicodeCMap(Dictionary<ushort, int> subsetGidToCodePoint)
    {
        var entries = new List<(ushort Gid, int CodePoint)>(subsetGidToCodePoint.Count);
        foreach (KeyValuePair<ushort, int> kvp in subsetGidToCodePoint) entries.Add((kvp.Key, kvp.Value));
        entries.Sort(static (a, b) => a.Gid.CompareTo(b.Gid));

        var sb = new StringBuilder(entries.Count * 20 + 256);
        sb.Append(
            "/CIDInit /ProcSet findresource begin\n12 dict begin\nbegincmap\n" +
            "/CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def\n" +
            "/CMapName /Adobe-Identity-UCS def\n/CMapType 2 def\n" +
            "1 begincodespacerange\n<0000> <FFFF>\nendcodespacerange\n");

        for (int idx = 0; idx < entries.Count;)
        {
            int batch = Math.Min(100, entries.Count - idx);
            sb.Append(CultureInfo.InvariantCulture, $"{batch} beginbfchar\n");
            for (int k = 0; k < batch; k++, idx++)
            {
                (ushort gid, int cp) = entries[idx];
                sb.Append(CultureInfo.InvariantCulture, $"<{gid:X4}> <");
                if (cp <= 0xFFFF) sb.Append(cp.ToString("X4", CultureInfo.InvariantCulture));
                else
                {
                    int adj = cp - 0x10000;
                    sb.Append(CultureInfo.InvariantCulture, $"{0xD800 + (adj >> 10):X4}{0xDC00 + (adj & 0x3FF):X4}");
                }
                sb.Append(">\n");
            }
            sb.Append("endbfchar\n");
        }
        sb.Append("endcmap\nCMapName currentdict /CMap defineresource pop\nend\nend\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    private static string ComputeDeterministicSubsetTag(string postScriptName, IReadOnlyList<ushort> newGidToOldGid)
    {
        var sb = new StringBuilder(postScriptName.Length + newGidToOldGid.Count * 5);
        sb.Append(postScriptName);
        foreach (ushort oldGid in newGidToOldGid) sb.Append(':').Append(oldGid.ToString(CultureInfo.InvariantCulture));
        byte[] hash = ManagedSha256.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
        Span<char> tag = stackalloc char[6];
        for (int i = 0; i < 6; i++) tag[i] = (char)('A' + (hash[i] % 26));
        return new string(tag);
    }

    private static ParsedFont? LoadSystemCjkFontCore()
    {
        foreach (string candidate in GetSystemFontCandidates())
        {
            if (!File.Exists(candidate)) continue;
            try
            {
                if (TrueTypeFontParser.TryParse(File.ReadAllBytes(candidate), 0, out ParsedFont? parsed) && parsed is not null)
                    return parsed;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    private static string[] GetSystemFontCandidates()
    {
        if (OperatingSystem.IsWindows())
        {
            string fontsDir = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
            return
            [
                Path.Combine(fontsDir, "msjh.ttc"), Path.Combine(fontsDir, "mingliu.ttc"),
                Path.Combine(fontsDir, "simsun.ttc"), Path.Combine(fontsDir, "msyh.ttc"),
                Path.Combine(fontsDir, "segoeui.ttf"), Path.Combine(fontsDir, "arial.ttf")
            ];
        }
        if (OperatingSystem.IsMacOS())
            return ["/System/Library/Fonts/PingFang.ttc", "/System/Library/Fonts/STHeiti Light.ttc", "/Library/Fonts/Arial Unicode.ttf"];
        if (OperatingSystem.IsAndroid())
            return
            [
                "/system/fonts/NotoSansCJK-Regular.ttc",
                "/system/fonts/Roboto-Regular.ttf",
                "/system/fonts/RobotoStatic-Regular.ttf",
                "/system/fonts/DroidSans.ttf",
                "/system/fonts/NotoSerif-Regular.ttf"
            ];
        if (OperatingSystem.IsLinux())
        {
            if (Morion.Graphics.Hardware.AndroidHostEnvironment.IsAndroidBionicHost())
                return
                [
                    "/system/fonts/NotoSansCJK-Regular.ttc",
                    "/system/fonts/Roboto-Regular.ttf",
                    "/system/fonts/RobotoStatic-Regular.ttf",
                    "/system/fonts/DroidSans.ttf",
                    "/system/fonts/NotoSerif-Regular.ttf"
                ];
            return
            [
                "/usr/share/fonts/opentype/noto/NotoSansCJK-Regular.ttc",
                "/usr/share/fonts/truetype/noto/NotoSansCJK-Regular.ttc",
                "/usr/share/fonts/noto-cjk/NotoSansCJK-Regular.ttc",
                "/usr/share/fonts/truetype/noto/NotoSans-Regular.ttf",
                "/usr/share/fonts/noto/NotoSans-Regular.ttf",
                "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
                "/usr/share/fonts/dejavu-sans-fonts/DejaVuSans.ttf",
                "/usr/share/fonts/TTF/DejaVuSans.ttf",
                "/usr/share/fonts/truetype/liberation/LiberationSans-Regular.ttf",
                "/usr/share/fonts/liberation-sans/LiberationSans-Regular.ttf"
            ];
        }
        return [];
    }

    private static byte[] CompressZlib(byte[] raw)
    {
        using var ms = new MemoryStream(Math.Max(256, raw.Length / 2));
        using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true)) zlib.Write(raw, 0, raw.Length);
        return ms.ToArray();
    }
}
