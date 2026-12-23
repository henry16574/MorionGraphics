using System.Text.Json;

namespace Morion.Graphics.Lottie;

public enum LottieTrackMatteType : byte
{
    None = 0,
    Alpha = 1,
    AlphaInverted = 2,
    Luma = 3,
    LumaInverted = 4
}

public sealed class LottieTextDocument
{
    public string Text { get; init; } = string.Empty;
    public string FontFamily { get; init; } = "Segoe UI";
    public float FontSize { get; init; } = 16f;
    public Color FillColor { get; init; } = Color.Black;
    public Color? StrokeColor { get; init; }
    public float StrokeWidth { get; init; }
    public TextAlign Justify { get; init; } = TextAlign.Left;
    public float LineHeight { get; init; }
}

public sealed class LottieMask
{
    public string Mode { get; init; } = "a";
    public bool Inverted { get; init; }
    public LottiePathShape? Path { get; init; }
    public LottieAnimatedProperty Opacity { get; init; } = LottieTransform.Static([100f]);
}

public sealed class LottieGradientFillShape : LottieShapeItem
{
    public int GradientType { get; init; } = 1; // 1=Linear, 2=Radial
    public LottieAnimatedProperty StartPoint { get; init; } = LottieTransform.Static([0f, 0f]);
    public LottieAnimatedProperty EndPoint { get; init; } = LottieTransform.Static([100f, 0f]);
    public int StopCount { get; init; }
    public LottieAnimatedProperty GradientColors { get; init; } = LottieTransform.Static([]);
    public LottieAnimatedProperty Opacity { get; init; } = LottieTransform.Static([100f]);
    public int FillRule { get; init; } = 1;
}

public sealed class LottieGradientStrokeShape : LottieShapeItem
{
    public int GradientType { get; init; } = 1;
    public LottieAnimatedProperty StartPoint { get; init; } = LottieTransform.Static([0f, 0f]);
    public LottieAnimatedProperty EndPoint { get; init; } = LottieTransform.Static([100f, 0f]);
    public int StopCount { get; init; }
    public LottieAnimatedProperty GradientColors { get; init; } = LottieTransform.Static([]);
    public LottieAnimatedProperty Opacity { get; init; } = LottieTransform.Static([100f]);
    public LottieAnimatedProperty Width { get; init; } = LottieTransform.Static([2f]);
    public StrokeCap LineCap { get; init; } = StrokeCap.Round;
    public StrokeJoin LineJoin { get; init; } = StrokeJoin.Round;
}

public sealed partial class LottieAnimation
{
    private static LottieTextDocument? ParseTextDocument(JsonElement layerEl)
    {
        if (!layerEl.TryGetProperty("t", out JsonElement tEl) || tEl.ValueKind != JsonValueKind.Object) return null;
        if (!tEl.TryGetProperty("d", out JsonElement dEl) || !dEl.TryGetProperty("k", out JsonElement kArr) ||
            kArr.ValueKind != JsonValueKind.Array || kArr.GetArrayLength() == 0)
        {
            return null;
        }

        JsonElement first = kArr[0];
        if (!first.TryGetProperty("s", out JsonElement doc)) doc = first;

        string text = doc.TryGetProperty("t", out JsonElement tVal) ? tVal.GetString() ?? "" : "";
        string font = doc.TryGetProperty("f", out JsonElement fVal) ? fVal.GetString() ?? "Segoe UI" : "Segoe UI";
        float size = ReadFloat(doc, "s", 16f);
        float lh = ReadFloat(doc, "lh", size * 1.2f);
        int justify = ReadInt(doc, "j", 0);
        TextAlign align = justify switch { 1 => TextAlign.Right, 2 => TextAlign.Center, _ => TextAlign.Left };

        Color fill = doc.TryGetProperty("fc", out JsonElement fcEl) ? ReadLottieRgbaColor(fcEl, Color.Black) : Color.Black;
        Color? stroke = doc.TryGetProperty("sc", out JsonElement scEl) ? ReadLottieRgbaColor(scEl, Color.Transparent) : null;
        float sw = ReadFloat(doc, "sw", 0f);

        return new LottieTextDocument
        {
            Text = text,
            FontFamily = string.IsNullOrWhiteSpace(font) ? "Segoe UI" : font,
            FontSize = MathF.Max(1f, size),
            FillColor = fill,
            StrokeColor = stroke,
            StrokeWidth = sw,
            Justify = align,
            LineHeight = lh
        };
    }

    private static Color ReadLottieRgbaColor(JsonElement arr, Color fallback)
    {
        if (arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() < 3) return fallback;
        float r = (float)arr[0].GetDouble();
        float g = (float)arr[1].GetDouble();
        float b = (float)arr[2].GetDouble();
        float a = arr.GetArrayLength() >= 4 ? (float)arr[3].GetDouble() : 1f;
        float scale = MathF.Max(r, MathF.Max(g, b)) > 1.001f ? 1f : 255f;
        return Color.Rgba(
            (byte)Math.Clamp(MathF.Round(r * scale), 0, 255),
            (byte)Math.Clamp(MathF.Round(g * scale), 0, 255),
            (byte)Math.Clamp(MathF.Round(b * scale), 0, 255),
            (byte)Math.Clamp(MathF.Round(a * (a > 1.001f ? 1f : 255f)), 0, 255));
    }

    private static void ParseMasks(JsonElement arr, List<LottieMask> output)
    {
        foreach (JsonElement m in arr.EnumerateArray())
        {
            string mode = m.TryGetProperty("mode", out JsonElement mEl) ? mEl.GetString() ?? "a" : "a";
            bool inv = m.TryGetProperty("inv", out JsonElement invEl) && invEl.ValueKind == JsonValueKind.True;
            LottieAnimatedProperty op = ParseProp(m, "o", [100f]);
            LottiePathShape? path = m.TryGetProperty("pt", out JsonElement ptEl) ? ParseMaskPath(ptEl) : null;
            output.Add(new LottieMask { Mode = mode, Inverted = inv, Opacity = op, Path = path });
        }
    }

    private static LottiePathShape ParseMaskPath(JsonElement ptEl)
    {
        var shape = new LottiePathShape { Type = "sh" };
        if (!ptEl.TryGetProperty("k", out JsonElement k)) return shape;
        if (ptEl.TryGetProperty("a", out JsonElement a) && a.ValueKind == JsonValueKind.Number && a.GetInt32() == 1 && k.ValueKind == JsonValueKind.Array)
        {
            ParsePathKeyframes(k, shape.PathKeyframes);
        }
        else if (k.ValueKind == JsonValueKind.Object)
        {
            return new LottiePathShape { Type = "sh", StaticPath = ParseBezier(k) };
        }
        return shape;
    }

    private static LottieGradientFillShape ParseGradientFill(JsonElement el, string ty, string nm, bool hd)
    {
        (int pCount, LottieAnimatedProperty colors) = ParseGradientColors(el);
        return new LottieGradientFillShape
        {
            Type = ty,
            Name = nm,
            Hidden = hd,
            GradientType = ReadInt(el, "t", 1),
            StartPoint = ParseProp(el, "s", [0f, 0f]),
            EndPoint = ParseProp(el, "e", [100f, 0f]),
            StopCount = pCount,
            GradientColors = colors,
            Opacity = ParseProp(el, "o", [100f]),
            FillRule = ReadInt(el, "r", 1)
        };
    }

    private static LottieGradientStrokeShape ParseGradientStroke(JsonElement el, string ty, string nm, bool hd)
    {
        (int pCount, LottieAnimatedProperty colors) = ParseGradientColors(el);
        return new LottieGradientStrokeShape
        {
            Type = ty,
            Name = nm,
            Hidden = hd,
            GradientType = ReadInt(el, "t", 1),
            StartPoint = ParseProp(el, "s", [0f, 0f]),
            EndPoint = ParseProp(el, "e", [100f, 0f]),
            StopCount = pCount,
            GradientColors = colors,
            Opacity = ParseProp(el, "o", [100f]),
            Width = ParseProp(el, "w", [2f]),
            LineCap = ReadInt(el, "lc", 2) switch { 1 => StrokeCap.Butt, 3 => StrokeCap.Square, _ => StrokeCap.Round },
            LineJoin = ReadInt(el, "lj", 2) switch { 1 => StrokeJoin.Miter, 3 => StrokeJoin.Bevel, _ => StrokeJoin.Round }
        };
    }

    private static (int StopCount, LottieAnimatedProperty Colors) ParseGradientColors(JsonElement parent)
    {
        if (!parent.TryGetProperty("g", out JsonElement gEl) || gEl.ValueKind != JsonValueKind.Object)
            return (0, LottieTransform.Static([]));

        int pCount = ReadInt(gEl, "p", 2);
        if (!gEl.TryGetProperty("k", out JsonElement kObj))
            return (pCount, LottieTransform.Static([]));

        if (kObj.ValueKind == JsonValueKind.Object && kObj.TryGetProperty("k", out JsonElement _))
        {
            return (pCount, ParseProp(gEl, "k", []));
        }
        return (pCount, new LottieAnimatedProperty { IsAnimated = false, StaticValue = ReadFloatArray(kObj, []) });
    }
}
