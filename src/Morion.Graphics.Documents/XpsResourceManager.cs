using System.Globalization;
using System.IO.Compression;
using System.Security;
using System.Text;
using Morion.Graphics.Imaging;
using Morion.Graphics.Typography;

namespace Morion.Graphics.Documents;

/// <summary>管理 OpenXPS (OPC) 套件內的影像去重嵌入、TrueType 字型子集嵌入、頁面關聯與文件中繼資料輸出。</summary>
internal sealed class XpsResourceManager
{
    private const string XpsNamespace = "http://schemas.microsoft.com/xps/2005/06";
    private const string FixedRepRelType = "http://schemas.microsoft.com/xps/2005/06/fixedrepresentation";
    private const string RequiredResourceRelType = "http://schemas.microsoft.com/xps/2005/06/required-resource";
    private const string CorePropsRelType = "http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties";
    private const string RelationshipsNamespace = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string ContentTypesNamespace = "http://schemas.openxmlformats.org/package/2006/content-types";

    private sealed record XpsImageEntry(string Uri, string ZipPath, byte[] PngBytes);

    internal sealed class XpsFontEntry
    {
        private readonly List<ushort> _orderedOldGids = [0];
        private readonly Dictionary<ushort, ushort> _oldGidToSubsetGid = new() { [0] = 0 };
        private readonly Dictionary<int, ushort> _codePointToSubsetGid = [];

        public XpsFontEntry(string uri, string zipPath, ParsedFont font)
        {
            Uri = uri;
            ZipPath = zipPath;
            Font = font;
        }

        public string Uri { get; }
        public string ZipPath { get; }
        public ParsedFont Font { get; }
        public bool HasUsedGlyphs => _orderedOldGids.Count > 1;

        public (ushort SubsetGid, int Advance1000) RegisterCodePoint(int codePoint)
        {
            ushort oldGid = Font.GetGlyphId(codePoint);
            ushort subsetGid = RegisterOldGlyph(oldGid);
            if (subsetGid != 0 && codePoint >= 0 && !_codePointToSubsetGid.ContainsKey(codePoint))
                _codePointToSubsetGid[codePoint] = subsetGid;
            return (subsetGid, Font.GetAdvanceWidth1000(oldGid));
        }

        public (ushort SubsetGid, int Advance1000) RegisterOldGlyphWithAdvance(ushort oldGid)
        {
            ushort subsetGid = RegisterOldGlyph(oldGid);
            return (subsetGid, Font.GetAdvanceWidth1000(oldGid));
        }

        public string BuildIndicesForText(string text)
        {
            var sb = new StringBuilder(text.Length * 8);
            bool first = true;
            foreach (Rune rune in text.EnumerateRunes())
            {
                if (!first) sb.Append(';');
                first = false;
                (ushort gid, int adv1000) = RegisterCodePoint(rune.Value);
                float adv100 = adv1000 / 10f;
                if (rune.Utf16SequenceLength == 2)
                    sb.Append(CultureInfo.InvariantCulture, $"(2:1){gid},{adv100:0.##}");
                else
                    sb.Append(CultureInfo.InvariantCulture, $"{gid},{adv100:0.##}");
            }
            return sb.ToString();
        }

        public string BuildIndicesForBlobRun(TextBlobRun run)
        {
            int count = run.GlyphIds.Length;
            float emSize = MathF.Max(1f, run.FontSize);
            float baseY = count > 0 ? run.Positions[0].Y : 0f;
            var sb = new StringBuilder(count * 12);
            for (int i = 0; i < count; i++)
            {
                if (i > 0) sb.Append(';');
                (ushort gid, int adv1000) = RegisterOldGlyphWithAdvance(run.GlyphIds[i]);
                float adv100 = i + 1 < count
                    ? ((run.Positions[i + 1].X - run.Positions[i].X) / emSize) * 100f
                    : adv1000 / 10f;
                float vOff100 = ((baseY - run.Positions[i].Y) / emSize) * 100f;
                if (MathF.Abs(vOff100) > 0.05f)
                    sb.Append(CultureInfo.InvariantCulture, $"{gid},{adv100:0.##},,{vOff100:0.##}");
                else
                    sb.Append(CultureInfo.InvariantCulture, $"{gid},{adv100:0.##}");
            }
            return sb.ToString();
        }

        public byte[] BuildSubsetFontBytes()
        {
            TrueTypeSubsetResult subset = TrueTypeFontSubsetter.CreateSubsetWithGlyphOrder(
                Font, _orderedOldGids, _codePointToSubsetGid);
            return subset.FontBytes;
        }

        private ushort RegisterOldGlyph(ushort oldGid)
        {
            if (_oldGidToSubsetGid.TryGetValue(oldGid, out ushort existing)) return existing;
            ushort subsetGid = (ushort)_orderedOldGids.Count;
            _orderedOldGids.Add(oldGid);
            _oldGidToSubsetGid[oldGid] = subsetGid;
            return subsetGid;
        }
    }

    private readonly Dictionary<RgbaImage, XpsImageEntry> _images = new(ReferenceEqualityComparer.Instance);
    private readonly List<XpsImageEntry> _orderedImages = [];
    private readonly Dictionary<ParsedFont, XpsFontEntry> _fonts = new(ReferenceEqualityComparer.Instance);
    private readonly List<XpsFontEntry> _orderedFonts = [];
    private readonly ParsedFont? _explicitFont;
    private readonly bool _autoDiscoverSystemFont;
    private readonly FontRegistry? _fontRegistry;

    public XpsResourceManager(byte[]? explicitFontBytes, bool autoDiscoverSystemFont, FontRegistry? fontRegistry)
    {
        _autoDiscoverSystemFont = autoDiscoverSystemFont;
        _fontRegistry = fontRegistry;
        if (explicitFontBytes is { Length: > 0 } &&
            TrueTypeFontParser.TryParse(explicitFontBytes, 0, out ParsedFont? parsed) &&
            parsed is not null &&
            CanSubsetTrueTypeFont(parsed))
        {
            _explicitFont = parsed;
        }
    }

    public string RegisterImage(RgbaImage image, HashSet<string> pageResources)
    {
        if (_images.TryGetValue(image, out XpsImageEntry? existing))
        {
            pageResources.Add(existing.Uri);
            return existing.Uri;
        }

        int idx = _orderedImages.Count + 1;
        string zipPath = $"Resources/Images/img_{idx}.png";
        string uri = "/" + zipPath;
        byte[] pngBytes = ImageCodec.EncodePng(image.Pixels, image.Width, image.Height);
        var entry = new XpsImageEntry(uri, zipPath, pngBytes);
        _images[image] = entry;
        _orderedImages.Add(entry);
        pageResources.Add(uri);
        return uri;
    }

    public XpsFontEntry? TryAcquireFontForText(string? fontFamily, int weight, bool italic, HashSet<string> pageResources)
    {
        ParsedFont? candidate = _explicitFont;
        if (candidate is null && _autoDiscoverSystemFont)
        {
            FontRegistry registry = _fontRegistry ?? FontRegistry.Default;
            if (registry.TryResolvePrimaryFont(fontFamily, weight, italic, out RegisteredFontFace? face) &&
                CanSubsetTrueTypeFont(face.Font))
            {
                candidate = face.Font;
            }
        }

        if (candidate is null) return null;
        return GetOrRegisterFont(candidate, pageResources);
    }

    public XpsFontEntry? TryAcquireFontForBlobRun(ParsedFont runFont, HashSet<string> pageResources)
    {
        if (!CanSubsetTrueTypeFont(runFont)) return null;
        return GetOrRegisterFont(runFont, pageResources);
    }

    public void WritePackage(
        ZipArchive zip,
        DocumentMetadata metadata,
        IReadOnlyList<(byte[] Utf8Buf, int Utf8Len, HashSet<string>? Resources)> pages)
    {
        WriteContentTypes(zip);
        WriteRootRelationships(zip);
        WriteCoreProperties(zip, metadata);
        WriteFixedDocumentSequence(zip);
        WriteFixedDocument(zip, metadata, pages);
        WriteImages(zip);
        WriteFonts(zip);
    }

    public static string EscapeXml(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        string clean = StripInvalidXmlChars(value);
        return SecurityElement.Escape(clean) ?? string.Empty;
    }

    public static string SanitizeXmlComment(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        string s = StripInvalidXmlChars(value);
        while (s.Contains("--", StringComparison.Ordinal))
            s = s.Replace("--", "- -", StringComparison.Ordinal);
        if (s.EndsWith('-')) s += " ";
        return s;
    }

    internal static string StripInvalidXmlChars(string value)
    {
        bool needsFilter = false;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c < 0x20 && c is not ('\t' or '\n' or '\r')) { needsFilter = true; break; }
        }
        if (!needsFilter) return value;
        var sb = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c >= 0x20 || c is '\t' or '\n' or '\r') sb.Append(c);
        }
        return sb.ToString();
    }

    private XpsFontEntry GetOrRegisterFont(ParsedFont font, HashSet<string> pageResources)
    {
        if (_fonts.TryGetValue(font, out XpsFontEntry? existing))
        {
            pageResources.Add(existing.Uri);
            return existing;
        }

        int idx = _orderedFonts.Count + 1;
        string zipPath = $"Resources/Fonts/font_{idx}.ttf";
        string uri = "/" + zipPath;
        var entry = new XpsFontEntry(uri, zipPath, font);
        _fonts[font] = entry;
        _orderedFonts.Add(entry);
        pageResources.Add(uri);
        return entry;
    }

    private static bool CanSubsetTrueTypeFont(ParsedFont font) =>
        !font.IsCffOpenType &&
        font.Tables.ContainsKey("glyf") &&
        font.Tables.ContainsKey("loca") &&
        font.Tables.ContainsKey("head") &&
        font.Tables.ContainsKey("hhea") &&
        font.Tables.ContainsKey("hmtx") &&
        font.Tables.ContainsKey("maxp");

    private static void WriteContentTypes(ZipArchive zip)
    {
        string xml =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
            $"<Types xmlns=\"{ContentTypesNamespace}\">\n" +
            "  <Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>\n" +
            "  <Default Extension=\"xml\" ContentType=\"application/xml\"/>\n" +
            "  <Default Extension=\"fdseq\" ContentType=\"application/vnd.ms-package.xps-fixeddocumentsequence+xml\"/>\n" +
            "  <Default Extension=\"fdoc\" ContentType=\"application/vnd.ms-package.xps-fixeddocument+xml\"/>\n" +
            "  <Default Extension=\"fpage\" ContentType=\"application/vnd.ms-package.xps-fixedpage+xml\"/>\n" +
            "  <Default Extension=\"png\" ContentType=\"image/png\"/>\n" +
            "  <Default Extension=\"ttf\" ContentType=\"application/vnd.ms-opentype\"/>\n" +
            "  <Override PartName=\"/docProps/core.xml\" ContentType=\"application/vnd.openxmlformats-package.core-properties+xml\"/>\n" +
            "</Types>\n";
        WriteZipText(zip, "[Content_Types].xml", xml);
    }

    private static void WriteRootRelationships(ZipArchive zip)
    {
        string xml =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
            $"<Relationships xmlns=\"{RelationshipsNamespace}\">\n" +
            $"  <Relationship Type=\"{FixedRepRelType}\" Target=\"/FixedDocumentSequence.fdseq\" Id=\"R1\"/>\n" +
            $"  <Relationship Type=\"{CorePropsRelType}\" Target=\"/docProps/core.xml\" Id=\"R2\"/>\n" +
            "</Relationships>\n";
        WriteZipText(zip, "_rels/.rels", xml);
    }

    private static void WriteCoreProperties(ZipArchive zip, DocumentMetadata metadata)
    {
        string created = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        string xml =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
            "<cp:coreProperties xmlns:cp=\"http://schemas.openxmlformats.org/package/2006/metadata/core-properties\"" +
            " xmlns:dc=\"http://purl.org/dc/elements/1.1/\"" +
            " xmlns:dcterms=\"http://purl.org/dc/terms/\"" +
            " xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">\n" +
            $"  <dc:title>{EscapeXml(metadata.Title)}</dc:title>\n" +
            $"  <dc:creator>{EscapeXml(metadata.Author)}</dc:creator>\n" +
            $"  <dc:subject>{EscapeXml(metadata.Subject)}</dc:subject>\n" +
            $"  <cp:keywords>{EscapeXml(metadata.Creator)}</cp:keywords>\n" +
            $"  <cp:lastModifiedBy>{EscapeXml(metadata.Creator)}</cp:lastModifiedBy>\n" +
            $"  <dcterms:created xsi:type=\"dcterms:W3CDTF\">{created}</dcterms:created>\n" +
            "</cp:coreProperties>\n";
        WriteZipText(zip, "docProps/core.xml", xml);
    }

    private static void WriteFixedDocumentSequence(ZipArchive zip)
    {
        string xml =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
            $"<FixedDocumentSequence xmlns=\"{XpsNamespace}\">\n" +
            "  <DocumentReference Source=\"Documents/1/FixedDocument.fdoc\"/>\n" +
            "</FixedDocumentSequence>\n";
        WriteZipText(zip, "FixedDocumentSequence.fdseq", xml);
    }

    private static void WriteFixedDocument(
        ZipArchive zip,
        DocumentMetadata metadata,
        IReadOnlyList<(byte[] Utf8Buf, int Utf8Len, HashSet<string>? Resources)> pages)
    {
        var fdoc = new StringBuilder(256 + pages.Count * 64);
        fdoc.Append(CultureInfo.InvariantCulture,
            $"<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<!-- {SanitizeXmlComment(metadata.Title)} -->\n<FixedDocument xmlns=\"{XpsNamespace}\">\n");

        for (int i = 0; i < pages.Count; i++)
        {
            int pageNumber = i + 1;
            string pageZipPath = $"Documents/1/Pages/{pageNumber}.fpage";
            fdoc.Append(CultureInfo.InvariantCulture, $"  <PageContent Source=\"/{pageZipPath}\"/>\n");
            WriteZipBytes(zip, pageZipPath, pages[i].Utf8Buf.AsSpan(0, pages[i].Utf8Len));

            if (pages[i].Resources is { Count: > 0 } pRes)
            {
                WritePageRelationships(zip, pageNumber, pRes);
            }
        }

        fdoc.Append("</FixedDocument>\n");
        WriteZipText(zip, "Documents/1/FixedDocument.fdoc", fdoc.ToString());
    }

    private static void WritePageRelationships(ZipArchive zip, int pageNumber, HashSet<string> resources)
    {
        var sb = new StringBuilder(256 + resources.Count * 128);
        sb.Append(CultureInfo.InvariantCulture,
            $"<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<Relationships xmlns=\"{RelationshipsNamespace}\">\n");
        int relId = 1;
        foreach (string uri in resources)
        {
            sb.Append(CultureInfo.InvariantCulture,
                $"  <Relationship Type=\"{RequiredResourceRelType}\" Target=\"{EscapeXml(uri)}\" Id=\"R{relId++}\"/>\n");
        }
        sb.Append("</Relationships>\n");
        WriteZipText(zip, $"Documents/1/Pages/_rels/{pageNumber}.fpage.rels", sb.ToString());
    }

    private void WriteImages(ZipArchive zip)
    {
        foreach (XpsImageEntry img in _orderedImages)
        {
            WriteZipBytes(zip, img.ZipPath, img.PngBytes);
        }
    }

    private void WriteFonts(ZipArchive zip)
    {
        foreach (XpsFontEntry font in _orderedFonts)
        {
            byte[] ttfBytes = font.BuildSubsetFontBytes();
            WriteZipBytes(zip, font.ZipPath, ttfBytes);
        }
    }

    private static void WriteZipText(ZipArchive zip, string entryPath, string xml) { byte[] b = System.Buffers.ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(xml.Length)); try { WriteZipBytes(zip, entryPath, b.AsSpan(0, Encoding.UTF8.GetBytes(xml, b))); } finally { System.Buffers.ArrayPool<byte>.Shared.Return(b); } } private static void WriteZipBytes(ZipArchive zip, string entryPath, ReadOnlySpan<byte> bytes)
    {
        ZipArchiveEntry entry = zip.CreateEntry(entryPath, CompressionLevel.Optimal);
        using Stream s = entry.Open();
        s.Write(bytes);
    }
}
