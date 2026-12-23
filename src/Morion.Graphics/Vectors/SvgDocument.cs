using System.Globalization;
using System.Xml;
using Morion.Graphics.Shaders;

namespace Morion.Graphics.Vectors;

public sealed class SvgGradientDef
{
    public string Id { get; init; } = string.Empty;
    public bool IsRadial { get; init; }
    public float X1 { get; init; }
    public float Y1 { get; init; }
    public float X2 { get; init; } = 1f;
    public float Y2 { get; init; }
    public float Cx { get; init; } = 0.5f;
    public float Cy { get; init; } = 0.5f;
    public float R { get; init; } = 0.5f;
    public bool UserSpaceOnUse { get; init; }
    public string? Href { get; init; }
    public TileMode SpreadMethod { get; init; } = TileMode.Clamp;
    public Transform2D? GradientTransform { get; init; }
    public List<GradientStop> Stops { get; } = [];
}

public sealed class SvgElementNode
{
    public string Tag { get; init; } = string.Empty;
    public string? Id { get; init; }
    public Dictionary<string, string> Attributes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> InlineStyles { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<SvgElementNode> Children { get; } = [];
    public string? TextContent { get; set; }
}

/// <summary>XXE 防護之完整 SVG 1.1 DOM 解析器（對應 Skia <c>SkSVGDOM</c>），支援 <c>&lt;g&gt;</c>、<c>&lt;defs&gt;</c>、<c>&lt;use&gt;</c>、<c>&lt;symbol&gt;</c>、CSS <c>&lt;style&gt;</c>、漸層、圖樣、濾鏡、裁切與遮罩。</summary>
public sealed partial class SvgDocument
{
    public SvgElementNode Root { get; }
    public float Width { get; }
    public float Height { get; }
    public RectF ViewBox { get; }
    public IReadOnlyDictionary<string, SvgElementNode> ElementsById { get; }
    public IReadOnlyDictionary<string, SvgGradientDef> Gradients { get; }
    public IReadOnlyDictionary<string, SvgFilterDef> Filters { get; }
    public IReadOnlyDictionary<string, SvgPatternDef> Patterns { get; }
    public IReadOnlyDictionary<string, Dictionary<string, string>> CssRules { get; }

    private SvgDocument(
        SvgElementNode root,
        float width,
        float height,
        RectF viewBox,
        Dictionary<string, SvgElementNode> elementsById,
        Dictionary<string, SvgGradientDef> gradients,
        Dictionary<string, SvgFilterDef> filters,
        Dictionary<string, SvgPatternDef> patterns,
        Dictionary<string, Dictionary<string, string>> cssRules)
    {
        Root = root;
        Width = width;
        Height = height;
        ViewBox = viewBox;
        ElementsById = elementsById;
        Gradients = gradients;
        Filters = filters;
        Patterns = patterns;
        CssRules = cssRules;
    }

    internal SvgDocument CreateView(SvgElementNode? rootOverride, RectF? viewBoxOverride)
    {
        RectF vb = viewBoxOverride ?? ViewBox;
        return new SvgDocument(
            rootOverride ?? Root,
            viewBoxOverride.HasValue ? vb.Width : Width,
            viewBoxOverride.HasValue ? vb.Height : Height,
            vb,
            (Dictionary<string, SvgElementNode>)ElementsById,
            (Dictionary<string, SvgGradientDef>)Gradients,
            (Dictionary<string, SvgFilterDef>)Filters,
            (Dictionary<string, SvgPatternDef>)Patterns,
            (Dictionary<string, Dictionary<string, string>>)CssRules);
    }

    public static SvgDocument Parse(string svgXml)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(svgXml);
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreWhitespace = false
        };
        using var sr = new StringReader(svgXml);
        using var reader = XmlReader.Create(sr, settings);

        var elementsById = new Dictionary<string, SvgElementNode>(StringComparer.Ordinal);
        var gradients = new Dictionary<string, SvgGradientDef>(StringComparer.Ordinal);
        var filters = new Dictionary<string, SvgFilterDef>(StringComparer.Ordinal);
        var patterns = new Dictionary<string, SvgPatternDef>(StringComparer.Ordinal);
        var cssRules = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        SvgElementNode? root = null;
        var stack = new Stack<SvgElementNode>();

        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element)
            {
                bool isEmpty = reader.IsEmptyElement;
                var finalNode = new SvgElementNode
                {
                    Tag = reader.LocalName,
                    Id = reader.GetAttribute("id")
                };
                if (reader.HasAttributes)
                {
                    while (reader.MoveToNextAttribute())
                        finalNode.Attributes[reader.LocalName] = reader.Value;
                    reader.MoveToElement();
                }
                if (finalNode.Attributes.TryGetValue("style", out string? inlineStyle))
                    ParseInlineStyle(inlineStyle, finalNode.InlineStyles);

                if (!string.IsNullOrEmpty(finalNode.Id)) elementsById[finalNode.Id] = finalNode;
                if (stack.Count > 0) stack.Peek().Children.Add(finalNode);
                else root ??= finalNode;

                if (!isEmpty)
                {
                    stack.Push(finalNode);
                }
                else if (finalNode.Tag is "linearGradient" or "radialGradient" && !string.IsNullOrEmpty(finalNode.Id))
                {
                    gradients[finalNode.Id] = BuildGradient(finalNode);
                }
            }
            else if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA)
            {
                if (stack.Count > 0)
                    stack.Peek().TextContent = (stack.Peek().TextContent ?? string.Empty) + reader.Value;
            }
            else if (reader.NodeType == XmlNodeType.EndElement)
            {
                if (stack.Count > 0)
                {
                    SvgElementNode finished = stack.Pop();
                    if (finished.Tag is "linearGradient" or "radialGradient" && !string.IsNullOrEmpty(finished.Id))
                        gradients[finished.Id] = BuildGradient(finished);
                    else if (finished.Tag.Equals("style", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(finished.TextContent))
                        ParseCssBlock(StripCssComments(finished.TextContent), cssRules);
                    else if (finished.Tag.Equals("filter", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(finished.Id))
                    {
                        if (TryBuildFilterDef(finished, out SvgFilterDef? fDef) && fDef is not null) filters[finished.Id] = fDef;
                    }
                    else if (finished.Tag.Equals("pattern", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(finished.Id))
                    {
                        if (TryBuildPatternDef(finished, out SvgPatternDef? pDef) && pDef is not null) patterns[finished.Id] = pDef;
                    }
                }
            }
        }

        if (root is null || !root.Tag.Equals("svg", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Root SVG element not found.");

        ResolveGradientInheritance(gradients);

        RectF viewBox = TryParseViewBox(root.Attributes.GetValueOrDefault("viewBox"), out RectF vb) ? vb : RectF.Empty;
        float w = ParseLength(root.Attributes.GetValueOrDefault("width"), viewBox.IsEmpty ? 300f : viewBox.Width);
        float h = ParseLength(root.Attributes.GetValueOrDefault("height"), viewBox.IsEmpty ? 150f : viewBox.Height);
        if (viewBox.IsEmpty) viewBox = new RectF(0f, 0f, w, h);

        return new SvgDocument(root, w, h, viewBox, elementsById, gradients, filters, patterns, cssRules);
    }

    private static void ResolveGradientInheritance(Dictionary<string, SvgGradientDef> gradients)
    {
        foreach (SvgGradientDef def in gradients.Values)
        {
            if (def.Stops.Count > 0 || string.IsNullOrEmpty(def.Href)) continue;
            var visited = new HashSet<string>(StringComparer.Ordinal) { def.Id };
            string? cur = def.Href;
            while (!string.IsNullOrEmpty(cur) && visited.Add(cur))
            {
                if (!gradients.TryGetValue(cur, out SvgGradientDef? parent)) break;
                if (parent.Stops.Count > 0)
                {
                    def.Stops.AddRange(parent.Stops);
                    break;
                }
                cur = parent.Href;
            }
        }
    }

    private static SvgGradientDef BuildGradient(SvgElementNode node)
    {
        bool radial = node.Tag.Equals("radialGradient", StringComparison.OrdinalIgnoreCase);
        bool userSpace = node.Attributes.GetValueOrDefault("gradientUnits", "").Equals("userSpaceOnUse", StringComparison.OrdinalIgnoreCase);
        string? rawHref = node.Attributes.GetValueOrDefault("href") ?? node.Attributes.GetValueOrDefault("xlink:href");
        string? href = !string.IsNullOrEmpty(rawHref) && rawHref.StartsWith('#') ? rawHref[1..] : null;
        TileMode spread = (node.Attributes.GetValueOrDefault("spreadMethod") ?? "").ToLowerInvariant() switch
        {
            "reflect" => TileMode.Mirror,
            "repeat" => TileMode.Repeat,
            _ => TileMode.Clamp
        };
        Transform2D? gradXf = node.Attributes.TryGetValue("gradientTransform", out string? gt)
            ? SvgDocumentRenderer.ParseTransformList(gt)
            : null;
        var def = new SvgGradientDef
        {
            Id = node.Id!,
            IsRadial = radial,
            UserSpaceOnUse = userSpace,
            Href = href,
            SpreadMethod = spread,
            GradientTransform = gradXf,
            X1 = ParsePercentOrNumber(node.Attributes.GetValueOrDefault("x1"), 0f),
            Y1 = ParsePercentOrNumber(node.Attributes.GetValueOrDefault("y1"), 0f),
            X2 = ParsePercentOrNumber(node.Attributes.GetValueOrDefault("x2"), 1f),
            Y2 = ParsePercentOrNumber(node.Attributes.GetValueOrDefault("y2"), 0f),
            Cx = ParsePercentOrNumber(node.Attributes.GetValueOrDefault("cx"), 0.5f),
            Cy = ParsePercentOrNumber(node.Attributes.GetValueOrDefault("cy"), 0.5f),
            R = ParsePercentOrNumber(node.Attributes.GetValueOrDefault("r"), 0.5f)
        };
        foreach (SvgElementNode child in node.Children)
        {
            if (!child.Tag.Equals("stop", StringComparison.OrdinalIgnoreCase)) continue;
            float offset = ParsePercentOrNumber(child.Attributes.GetValueOrDefault("offset"), 0f);
            string? stopClr = child.InlineStyles.GetValueOrDefault("stop-color") ?? child.Attributes.GetValueOrDefault("stop-color");
            string? stopOp = child.InlineStyles.GetValueOrDefault("stop-opacity") ?? child.Attributes.GetValueOrDefault("stop-opacity");
            Color clr = TryParseSvgColor(stopClr, out Color c) ? c : Color.Black;
            float stopAlpha = ParseFloat(stopOp, 1f);
            def.Stops.Add(new GradientStop(Math.Clamp(offset, 0f, 1f), clr.ScaleAlpha(stopAlpha)));
        }
        return def;
    }

    internal static void ParseInlineStyle(string style, Dictionary<string, string> attrs)
    {
        foreach (string decl in style.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = decl.IndexOf(':');
            if (colon <= 0) continue;
            string k = decl[..colon].Trim();
            string v = decl[(colon + 1)..].Trim();
            attrs[k] = v;
        }
    }

    internal static bool TryParseSvgColor(string? value, out Color color)
    {
        color = Color.Transparent;
        if (string.IsNullOrWhiteSpace(value)) return false;
        string v = value.Trim();
        if (v.Equals("none", StringComparison.OrdinalIgnoreCase)) return false;
        if (v.Equals("transparent", StringComparison.OrdinalIgnoreCase)) { color = Color.Transparent; return true; }
        if (Color.TryParseHex(v, out color)) return true;

        if ((v.StartsWith("rgb(", StringComparison.OrdinalIgnoreCase) || v.StartsWith("rgba(", StringComparison.OrdinalIgnoreCase)) && v.EndsWith(')'))
        {
            bool hasAlpha = v[3] is 'a' or 'A';
            string[] parts = v[(hasAlpha ? 5 : 4)..^1].Split(',');
            if (parts.Length >= (hasAlpha ? 4 : 3) &&
                TryParseRgbChannel(parts[0], out byte r) &&
                TryParseRgbChannel(parts[1], out byte g) &&
                TryParseRgbChannel(parts[2], out byte b))
            {
                byte a = 255;
                if (hasAlpha && TryParseAlphaChannel(parts[3], out byte pa)) a = pa;
                color = new Color(r, g, b, a);
                return true;
            }
            return false;
        }

        if ((v.StartsWith("hsl(", StringComparison.OrdinalIgnoreCase) || v.StartsWith("hsla(", StringComparison.OrdinalIgnoreCase)) && v.EndsWith(')'))
        {
            bool hasAlpha = v[3] is 'a' or 'A';
            string[] parts = v[(hasAlpha ? 5 : 4)..^1].Split(',');
            if (parts.Length >= (hasAlpha ? 4 : 3) &&
                float.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float hDeg) &&
                TryParsePercentUnit(parts[1], out float sat) &&
                TryParsePercentUnit(parts[2], out float light))
            {
                byte a = 255;
                if (hasAlpha && TryParseAlphaChannel(parts[3], out byte pa)) a = pa;
                color = HslToColor(hDeg, sat, light, a);
                return true;
            }
            return false;
        }

        return SvgNamedColors.TryGetColor(v, out color);
    }

    private static bool TryParseRgbChannel(string raw, out byte value)
    {
        string s = raw.Trim();
        if (s.EndsWith('%') && float.TryParse(s[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out float pct))
        {
            value = (byte)Math.Clamp(MathF.Round(pct * 2.55f), 0f, 255f);
            return true;
        }
        if (float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float f))
        {
            value = (byte)Math.Clamp(MathF.Round(f), 0f, 255f);
            return true;
        }
        value = 0;
        return false;
    }

    private static bool TryParseAlphaChannel(string raw, out byte alpha)
    {
        string s = raw.Trim();
        if (s.EndsWith('%') && float.TryParse(s[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out float pct))
        {
            alpha = (byte)Math.Clamp(MathF.Round(pct * 2.55f), 0f, 255f);
            return true;
        }
        if (float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float f))
        {
            alpha = (byte)Math.Clamp(MathF.Round(f * 255f), 0f, 255f);
            return true;
        }
        alpha = 255;
        return false;
    }

    private static bool TryParsePercentUnit(string raw, out float value)
    {
        string s = raw.Trim();
        if (s.EndsWith('%') && float.TryParse(s[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out float pct))
        {
            value = Math.Clamp(pct * 0.01f, 0f, 1f);
            return true;
        }
        value = 0f;
        return false;
    }

    private static Color HslToColor(float hDeg, float s, float l, byte a)
    {
        float h = ((hDeg % 360f) + 360f) % 360f / 360f;
        if (s <= 1e-6f)
        {
            byte gray = (byte)Math.Clamp(MathF.Round(l * 255f), 0f, 255f);
            return new Color(gray, gray, gray, a);
        }
        float q = l < 0.5f ? l * (1f + s) : l + s - (l * s);
        float p = (2f * l) - q;
        float r = HueToRgb(p, q, h + (1f / 3f));
        float g = HueToRgb(p, q, h);
        float b = HueToRgb(p, q, h - (1f / 3f));
        return new Color(
            (byte)Math.Clamp(MathF.Round(r * 255f), 0f, 255f),
            (byte)Math.Clamp(MathF.Round(g * 255f), 0f, 255f),
            (byte)Math.Clamp(MathF.Round(b * 255f), 0f, 255f),
            a);
    }

    private static float HueToRgb(float p, float q, float t)
    {
        if (t < 0f) t += 1f;
        if (t > 1f) t -= 1f;
        if (t < 1f / 6f) return p + ((q - p) * 6f * t);
        if (t < 0.5f) return q;
        if (t < 2f / 3f) return p + ((q - p) * ((2f / 3f) - t) * 6f);
        return p;
    }

    internal static bool TryParseViewBox(string? raw, out RectF vb)
    {
        vb = RectF.Empty;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string[] parts = raw.Split([' ', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 4 &&
            float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x) &&
            float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y) &&
            float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float w) &&
            float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float h) && w > 0f && h > 0f)
        {
            vb = new RectF(x, y, w, h);
            return true;
        }
        return false;
    }

    internal static float ParseLength(string? s, float fallback, float referenceLength = 100f)
    {
        if (string.IsNullOrWhiteSpace(s)) return fallback;
        string clean = s.Trim();
        float scale = 1f;
        if (clean.EndsWith("px", StringComparison.OrdinalIgnoreCase)) { clean = clean[..^2]; }
        else if (clean.EndsWith("pt", StringComparison.OrdinalIgnoreCase)) { clean = clean[..^2]; scale = 96f / 72f; }
        else if (clean.EndsWith("pc", StringComparison.OrdinalIgnoreCase)) { clean = clean[..^2]; scale = 16f; }
        else if (clean.EndsWith("in", StringComparison.OrdinalIgnoreCase)) { clean = clean[..^2]; scale = 96f; }
        else if (clean.EndsWith("cm", StringComparison.OrdinalIgnoreCase)) { clean = clean[..^2]; scale = 96f / 2.54f; }
        else if (clean.EndsWith("mm", StringComparison.OrdinalIgnoreCase)) { clean = clean[..^2]; scale = 96f / 25.4f; }
        else if (clean.EndsWith("rem", StringComparison.OrdinalIgnoreCase)) { clean = clean[..^3]; scale = 16f; }
        else if (clean.EndsWith("em", StringComparison.OrdinalIgnoreCase)) { clean = clean[..^2]; scale = 16f; }
        else if (clean.EndsWith('%')) { clean = clean[..^1]; scale = referenceLength * 0.01f; }
        return float.TryParse(clean, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v * scale : fallback;
    }

    internal static float ParsePercentOrNumber(string? s, float fallback)
    {
        if (string.IsNullOrWhiteSpace(s)) return fallback;
        string t = s.Trim();
        if (t.EndsWith('%') && float.TryParse(t[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out float p))
            return p * 0.01f;
        return float.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : fallback;
    }

    internal static float ParseFloat(string? s, float fallback) =>
        float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : fallback;
}
