using System.Buffers;
using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Morion.Graphics.Imaging;

public readonly record struct SvgImageMetadata(
    int WidthPx,
    int HeightPx,
    double ViewBoxMinX,
    double ViewBoxMinY,
    double ViewBoxWidth,
    double ViewBoxHeight,
    bool HasViewBox,
    bool HasExplicitDimensions);

/// <summary>純託管 XXE-safe SVG (<c>image/svg+xml</c>) 偵測與尺寸中繼資料解析器。</summary>
public static class SvgInspector
{
    public const string ContentType = "image/svg+xml";
    public const string Extension = "svg";
    public const int DefaultFallbackWidthPx = 300;
    public const int DefaultFallbackHeightPx = 150;

    private static readonly SearchValues<byte> AsciiWhitespaceBytes = SearchValues.Create(" \t\r\n"u8);
    private static readonly SearchValues<char> ViewBoxSeparators = SearchValues.Create(" ,\t\r\n");

    public static bool IsSvg(ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<byte> span = SkipBomAndWhitespace(data);
        if (span.Length < 4 || span[0] != (byte)'<') return false;

        ReadOnlySpan<byte> probe = span[..Math.Min(span.Length, 4096)];
        int pos = 0;
        while (pos < probe.Length)
        {
            while (pos < probe.Length && AsciiWhitespaceBytes.Contains(probe[pos])) pos++;
            if (pos >= probe.Length || probe[pos] != (byte)'<') return false;

            if (pos + 1 < probe.Length && probe[pos + 1] == (byte)'?')
            {
                int endPi = probe[pos..].IndexOf("?>"u8);
                if (endPi < 0) return false;
                pos += endPi + 2;
                continue;
            }

            if (pos + 3 < probe.Length && probe.Slice(pos, 4).SequenceEqual("<!--"u8))
            {
                int endComment = probe[pos..].IndexOf("-->"u8);
                if (endComment < 0) return false;
                pos += endComment + 3;
                continue;
            }

            if (pos + 2 < probe.Length && probe[pos + 1] == (byte)'!')
            {
                int endDecl = probe[pos..].IndexOf((byte)'>');
                if (endDecl < 0) return false;
                pos += endDecl + 1;
                continue;
            }

            return MatchesSvgStartTag(probe[pos..]);
        }

        return false;
    }

    public static bool TryInspect(ReadOnlySpan<byte> data, out ImageInfo info)
    {
        if (TryParseMetadata(data, out SvgImageMetadata meta))
        {
            info = new ImageInfo(ImageFormat.Svg, meta.WidthPx, meta.HeightPx, ContentType, Extension);
            return true;
        }
        info = default;
        return false;
    }

    public static SvgImageMetadata ParseMetadata(string svgXml)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(svgXml);
        return TryParseMetadata(Encoding.UTF8.GetBytes(svgXml), out SvgImageMetadata meta)
            ? meta
            : throw new InvalidDataException("Data is not a valid SVG XML document.");
    }

    public static bool TryParseMetadata(ReadOnlySpan<byte> data, out SvgImageMetadata metadata)
    {
        metadata = default;
        if (!IsSvg(data)) return false;

        XDocument doc;
        try
        {
            using var ms = new MemoryStream(data.ToArray(), writable: false);
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using var reader = XmlReader.Create(ms, settings);
            doc = XDocument.Load(reader, LoadOptions.None);
        }
        catch (Exception ex) when (ex is XmlException or InvalidDataException or IOException)
        {
            return false;
        }

        XElement? root = doc.Root;
        if (root is null || !string.Equals(root.Name.LocalName, "svg", StringComparison.OrdinalIgnoreCase)) return false;

        bool hasViewBox = TryParseViewBox(
            GetAttributeCaseInsensitive(root, "viewBox"),
            out double vbMinX, out double vbMinY, out double vbW, out double vbH);

        bool hasW = TryParseSvgLength(GetAttributeCaseInsensitive(root, "width"), hasViewBox ? vbW : null, out double rawW, out bool wIsPct);
        bool hasH = TryParseSvgLength(GetAttributeCaseInsensitive(root, "height"), hasViewBox ? vbH : null, out double rawH, out bool hIsPct);
        bool explicitW = hasW && !wIsPct && rawW > 0;
        bool explicitH = hasH && !hIsPct && rawH > 0;

        (double resolvedW, double resolvedH) = (explicitW, explicitH, hasViewBox) switch
        {
            (true, true, _) => (rawW, rawH),
            (true, false, true) => (rawW, rawW * (vbH / vbW)),
            (false, true, true) => (rawH * (vbW / vbH), rawH),
            (false, false, true) => (hasW && wIsPct && rawW > 0 ? rawW : vbW, hasH && hIsPct && rawH > 0 ? rawH : vbH),
            _ => (explicitW ? rawW : DefaultFallbackWidthPx, explicitH ? rawH : DefaultFallbackHeightPx)
        };

        int widthPx = (int)Math.Round(Math.Clamp(resolvedW, 1.0, 65535.0));
        int heightPx = (int)Math.Round(Math.Clamp(resolvedH, 1.0, 65535.0));

        metadata = new SvgImageMetadata(
            widthPx, heightPx,
            hasViewBox ? vbMinX : 0.0, hasViewBox ? vbMinY : 0.0,
            hasViewBox ? vbW : 0.0, hasViewBox ? vbH : 0.0,
            hasViewBox, explicitW && explicitH);
        return true;
    }

    private static bool TryParseViewBox(string? raw, out double minX, out double minY, out double width, out double height)
    {
        minX = minY = width = height = 0.0;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        Span<double> values = stackalloc double[4];
        int count = 0;
        ReadOnlySpan<char> remaining = raw.AsSpan();
        while (!remaining.IsEmpty)
        {
            int nonSep = remaining.IndexOfAnyExcept(ViewBoxSeparators);
            if (nonSep < 0) break;

            remaining = remaining[nonSep..];
            int nextSep = remaining.IndexOfAny(ViewBoxSeparators);
            ReadOnlySpan<char> token = nextSep < 0 ? remaining : remaining[..nextSep];
            if (count >= 4 || !double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) || !double.IsFinite(v))
                return false;

            values[count++] = v;
            remaining = nextSep < 0 ? ReadOnlySpan<char>.Empty : remaining[(nextSep + 1)..];
        }

        if (count != 4 || values[2] <= 0.0 || values[3] <= 0.0) return false;
        (minX, minY, width, height) = (values[0], values[1], values[2], values[3]);
        return true;
    }

    private static bool TryParseSvgLength(string? raw, double? percentageBasis, out double pixels, out bool isPercentage)
    {
        pixels = 0.0;
        isPercentage = false;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        ReadOnlySpan<char> span = raw.AsSpan().Trim();
        int numEnd = 0;
        while (numEnd < span.Length && (char.IsAsciiDigit(span[numEnd]) || span[numEnd] is '.' or '+' or '-' or 'e' or 'E')) numEnd++;
        if (numEnd == 0 || !double.TryParse(span[..numEnd], NumberStyles.Float, CultureInfo.InvariantCulture, out double val) ||
            !double.IsFinite(val) || val <= 0.0)
            return false;

        ReadOnlySpan<char> unit = span[numEnd..].Trim();
        if (unit.IsEmpty || unit.Equals("px", StringComparison.OrdinalIgnoreCase)) { pixels = val; return true; }
        if (unit.Equals("pt", StringComparison.OrdinalIgnoreCase)) { pixels = val * (96.0 / 72.0); return true; }
        if (unit.Equals("pc", StringComparison.OrdinalIgnoreCase)) { pixels = val * 16.0; return true; }
        if (unit.Equals("in", StringComparison.OrdinalIgnoreCase)) { pixels = val * 96.0; return true; }
        if (unit.Equals("cm", StringComparison.OrdinalIgnoreCase)) { pixels = val * (96.0 / 2.54); return true; }
        if (unit.Equals("mm", StringComparison.OrdinalIgnoreCase)) { pixels = val * (96.0 / 25.4); return true; }
        if (unit.Equals("em", StringComparison.OrdinalIgnoreCase) || unit.Equals("rem", StringComparison.OrdinalIgnoreCase)) { pixels = val * 16.0; return true; }
        if (unit.Length == 1 && unit[0] == '%')
        {
            isPercentage = true;
            if (percentageBasis is > 0.0) { pixels = percentageBasis.Value * (val / 100.0); return true; }
        }
        return false;
    }

    private static string? GetAttributeCaseInsensitive(XElement element, string localName)
    {
        foreach (XAttribute attr in element.Attributes())
        {
            if (string.Equals(attr.Name.LocalName, localName, StringComparison.OrdinalIgnoreCase)) return attr.Value;
        }
        return null;
    }

    private static ReadOnlySpan<byte> SkipBomAndWhitespace(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF) data = data[3..];
        int firstNonWs = data.IndexOfAnyExcept(AsciiWhitespaceBytes);
        return firstNonWs < 0 ? ReadOnlySpan<byte>.Empty : data[firstNonWs..];
    }

    private static bool MatchesSvgStartTag(ReadOnlySpan<byte> tag)
    {
        if (tag.Length < 4 || tag[0] != (byte)'<') return false;
        int i = 1, colonIdx = -1;
        while (i < tag.Length)
        {
            byte b = tag[i];
            if (b is (byte)'>' or (byte)'/' || AsciiWhitespaceBytes.Contains(b)) break;
            if (b == (byte)':') colonIdx = i;
            if (++i > 40) return false;
        }
        int localStart = colonIdx >= 0 ? colonIdx + 1 : 1;
        return i < tag.Length && i - localStart == 3 &&
               (tag[localStart] is (byte)'s' or (byte)'S') &&
               (tag[localStart + 1] is (byte)'v' or (byte)'V') &&
               (tag[localStart + 2] is (byte)'g' or (byte)'G');
    }
}
