using System.Text;

namespace Morion.Graphics.Vectors;

public sealed record SvgFilterDef(
    string Id,
    float Dx,
    float Dy,
    float StdDeviation,
    Color FloodColor,
    bool IsShadow,
    float StdDeviationY = -1f,
    bool IsOffsetOnly = false)
{
    public float EffectiveStdDeviationY => StdDeviationY >= 0f ? StdDeviationY : StdDeviation;
}

public sealed record SvgPatternDef(
    string Id,
    SvgElementNode Element,
    float X,
    float Y,
    float Width,
    float Height,
    bool UserSpaceOnUse);

public sealed partial class SvgDocument
{
    internal static string StripCssComments(string css)
    {
        if (!css.Contains("/*", StringComparison.Ordinal)) return css;
        var sb = new StringBuilder(css.Length);
        int i = 0;
        while (i < css.Length)
        {
            int start = css.IndexOf("/*", i, StringComparison.Ordinal);
            if (start < 0) { sb.Append(css, i, css.Length - i); break; }
            sb.Append(css, i, start - i);
            int end = css.IndexOf("*/", start + 2, StringComparison.Ordinal);
            if (end < 0) break;
            i = end + 2;
        }
        return sb.ToString();
    }

    internal static void ParseCssBlock(string css, Dictionary<string, Dictionary<string, string>> target)
    {
        if (string.IsNullOrWhiteSpace(css)) return;
        int i = 0;
        while (i < css.Length)
        {
            int open = css.IndexOf('{', i);
            if (open < 0) break;
            int close = css.IndexOf('}', open + 1);
            if (close < 0) break;

            string selectors = css[i..open].Trim();
            string body = css[(open + 1)..close];
            var decls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            ParseInlineStyle(body, decls);

            foreach (string sel in selectors.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                string key = sel.Trim();
                if (key.Length == 0) continue;
                if (!target.TryGetValue(key, out Dictionary<string, string>? existing))
                    target[key] = existing = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (KeyValuePair<string, string> kv in decls) existing[kv.Key] = kv.Value;
            }
            i = close + 1;
        }
    }

    internal string? ResolveAttributeWithCss(SvgElementNode node, string name)
    {
        // CSS/SVG cascade: inline style > #id > .class (last match wins) > tag > presentation attribute
        if (node.InlineStyles.TryGetValue(name, out string? inlineVal)) return inlineVal;

        if (!string.IsNullOrWhiteSpace(node.Id) &&
            CssRules.TryGetValue("#" + node.Id.Trim(), out Dictionary<string, string>? idMap) &&
            idMap.TryGetValue(name, out string? idVal))
        {
            return idVal;
        }

        if (node.Attributes.TryGetValue("class", out string? clsAttr) && !string.IsNullOrWhiteSpace(clsAttr))
        {
            string? lastClsVal = null;
            foreach (string cls in clsAttr.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (CssRules.TryGetValue("." + cls.Trim(), out Dictionary<string, string>? clsMap) &&
                    clsMap.TryGetValue(name, out string? clsVal))
                {
                    lastClsVal = clsVal;
                }
            }
            if (lastClsVal is not null) return lastClsVal;
        }

        if (CssRules.TryGetValue(node.Tag, out Dictionary<string, string>? tagMap) &&
            tagMap.TryGetValue(name, out string? tagVal))
        {
            return tagVal;
        }

        if (node.Attributes.TryGetValue(name, out string? attrVal)) return attrVal;
        return null;
    }

    private static bool TryBuildFilterDef(SvgElementNode filterNode, out SvgFilterDef? def)
    {
        def = null;
        float dx = 0f, dy = 0f, stdDevX = 0f, stdDevY = 0f;
        Color flood = Color.Rgba(0, 0, 0, 110);
        bool supported = false, hasOffset = false, hasFloodOrDropShadow = false;

        foreach (SvgElementNode child in filterNode.Children)
        {
            if (child.Tag.Equals("feDropShadow", StringComparison.OrdinalIgnoreCase))
            {
                dx = ParseFloat(child.Attributes.GetValueOrDefault("dx"), 2f);
                dy = ParseFloat(child.Attributes.GetValueOrDefault("dy"), 2f);
                ParseStdDeviation(child.Attributes.GetValueOrDefault("stdDeviation"), 2f, out stdDevX, out stdDevY);
                Color c = TryParseSvgColor(child.Attributes.GetValueOrDefault("flood-color"), out Color fc) ? fc : Color.Black;
                float op = Math.Clamp(ParseFloat(child.Attributes.GetValueOrDefault("flood-opacity"), 0.5f), 0f, 1f);
                flood = c.ScaleAlpha(op);
                supported = true;
                hasFloodOrDropShadow = true;
            }
            else if (child.Tag.Equals("feOffset", StringComparison.OrdinalIgnoreCase))
            {
                dx += ParseFloat(child.Attributes.GetValueOrDefault("dx"), 0f);
                dy += ParseFloat(child.Attributes.GetValueOrDefault("dy"), 0f);
                supported = true;
                hasOffset = true;
            }
            else if (child.Tag.Equals("feGaussianBlur", StringComparison.OrdinalIgnoreCase))
            {
                ParseStdDeviation(child.Attributes.GetValueOrDefault("stdDeviation"), 2f, out stdDevX, out stdDevY);
                supported = true;
            }
            else if (child.Tag.Equals("feFlood", StringComparison.OrdinalIgnoreCase))
            {
                Color c = TryParseSvgColor(child.Attributes.GetValueOrDefault("flood-color"), out Color fc) ? fc : Color.Black;
                float op = Math.Clamp(ParseFloat(child.Attributes.GetValueOrDefault("flood-opacity"), 0.45f), 0f, 1f);
                flood = c.ScaleAlpha(op);
                supported = true;
                hasFloodOrDropShadow = true;
            }
        }
        if (!supported) return false;
        def = new SvgFilterDef(
            filterNode.Id!, dx, dy, stdDevX, flood,
            IsShadow: hasFloodOrDropShadow,
            StdDeviationY: stdDevY,
            IsOffsetOnly: hasOffset && !hasFloodOrDropShadow);
        return true;
    }

    private static void ParseStdDeviation(string? raw, float fallback, out float sx, out float sy)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            sx = sy = MathF.Max(0f, fallback);
            return;
        }
        string[] parts = raw.Split([' ', ',', '\t'], StringSplitOptions.RemoveEmptyEntries);
        sx = parts.Length >= 1 ? MathF.Max(0f, ParseFloat(parts[0], fallback)) : MathF.Max(0f, fallback);
        sy = parts.Length >= 2 ? MathF.Max(0f, ParseFloat(parts[1], sx)) : sx;
    }

    private static bool TryBuildPatternDef(SvgElementNode patNode, out SvgPatternDef? def)
    {
        bool userSpace = patNode.Attributes.GetValueOrDefault("patternUnits", "").Equals("userSpaceOnUse", StringComparison.OrdinalIgnoreCase);
        float w = userSpace
            ? ParseLength(patNode.Attributes.GetValueOrDefault("width"), 0f)
            : ParsePercentOrNumber(patNode.Attributes.GetValueOrDefault("width"), 0f);
        float h = userSpace
            ? ParseLength(patNode.Attributes.GetValueOrDefault("height"), 0f)
            : ParsePercentOrNumber(patNode.Attributes.GetValueOrDefault("height"), 0f);
        if (w <= 1e-4f || h <= 1e-4f) { def = null; return false; }
        float x = userSpace
            ? ParseLength(patNode.Attributes.GetValueOrDefault("x"), 0f)
            : ParsePercentOrNumber(patNode.Attributes.GetValueOrDefault("x"), 0f);
        float y = userSpace
            ? ParseLength(patNode.Attributes.GetValueOrDefault("y"), 0f)
            : ParsePercentOrNumber(patNode.Attributes.GetValueOrDefault("y"), 0f);
        def = new SvgPatternDef(patNode.Id!, patNode, x, y, w, h, userSpace);
        return true;
    }
}
