using System.Text.Json;

namespace Morion.Graphics.Lottie;

public enum LottieLayerType
{
    Precomp = 0,
    Solid = 1,
    Image = 2,
    Null = 3,
    Shape = 4,
    Text = 5,
    Camera = 13
}

public sealed record LottieKeyframe(
    float Time,
    float[] StartValue,
    float[]? EndValue,
    PointF OutTangent = default,
    PointF InTangent = default,
    bool Hold = false);

public sealed class LottieAnimatedProperty
{
    public bool IsAnimated { get; init; }
    public float[] StaticValue { get; init; } = [];
    public List<LottieKeyframe> Keyframes { get; } = [];
    public string? Expression { get; init; }
    internal LottieExpressionProgram? CompiledExpression { get; init; }
    internal LottieAnimatedProperty[]? SplitAxes { get; init; }

    public float EvaluateScalar(float frame, float fallback = 0f) =>
        EvaluateRawScalar(frame, fallback);

    internal float EvaluateRawScalar(float frame, float fallback = 0f)
    {
        float[] v = EvaluateRawArray(frame);
        return v.Length > 0 ? v[0] : fallback;
    }

    internal float EvaluateScalar(
        float frame, LottieAnimation anim, LottieLayer? layer, IReadOnlyDictionary<int, LottieLayer>? byIndex, float fallback = 0f)
    {
        var ctx = new LottieExpressionContext(anim, layer, this, frame, byIndex);
        float[] v = EvaluateArray(frame, in ctx);
        return v.Length > 0 ? v[0] : fallback;
    }

    public PointF EvaluatePoint(float frame, PointF fallback = default) =>
        EvaluateRawPoint(frame, fallback);

    internal PointF EvaluateRawPoint(float frame, PointF fallback = default)
    {
        float[] v = EvaluateRawArray(frame);
        return v.Length >= 2 ? new PointF(v[0], v[1]) : fallback;
    }

    internal PointF EvaluatePoint(
        float frame, LottieAnimation anim, LottieLayer? layer, IReadOnlyDictionary<int, LottieLayer>? byIndex, PointF fallback = default)
    {
        var ctx = new LottieExpressionContext(anim, layer, this, frame, byIndex);
        float[] v = EvaluateArray(frame, in ctx);
        return v.Length >= 2 ? new PointF(v[0], v[1]) : fallback;
    }

    internal float[] EvaluateArray(float frame, in LottieExpressionContext ctx)
    {
        if (SplitAxes is { Length: >= 2 })
        {
            float[] combined = new float[SplitAxes.Length];
            for (int i = 0; i < SplitAxes.Length; i++)
            {
                LottieAnimatedProperty ax = SplitAxes[i];
                var subCtx = new LottieExpressionContext(ctx.Animation, ctx.Layer, ax, frame, ctx.ByIndex);
                float[] av = ax.EvaluateArray(frame, in subCtx);
                combined[i] = av.Length > 0 ? av[0] : 0f;
            }
            return combined;
        }

        float[] baseVal = EvaluateRawArray(frame);
        if (CompiledExpression is not null &&
            LottieExpressionEvaluator.TryEvaluate(CompiledExpression, baseVal, in ctx, out float[] exprVal))
        {
            return exprVal;
        }
        return baseVal;
    }

    public float[] EvaluateArray(float frame) => EvaluateRawArray(frame);

    internal float[] EvaluateRawArray(float frame)
    {
        if (SplitAxes is { Length: >= 2 })
        {
            float[] combined = new float[SplitAxes.Length];
            for (int i = 0; i < SplitAxes.Length; i++)
                combined[i] = SplitAxes[i].EvaluateRawScalar(frame);
            return combined;
        }
        if (!IsAnimated || Keyframes.Count == 0) return StaticValue;
        if (frame <= Keyframes[0].Time) return Keyframes[0].StartValue;
        if (frame >= Keyframes[^1].Time) return Keyframes[^1].StartValue;

        for (int i = 0; i < Keyframes.Count - 1; i++)
        {
            LottieKeyframe k0 = Keyframes[i];
            LottieKeyframe k1 = Keyframes[i + 1];
            if (frame < k0.Time || frame > k1.Time) continue;
            if (k0.Hold || k1.Time <= k0.Time) return k0.StartValue;

            float t = (frame - k0.Time) / (k1.Time - k0.Time);
            float eased = SolveCubicBezierY(t, k0.OutTangent, k0.InTangent);
            float[] endVal = k0.EndValue ?? k1.StartValue;
            int n = Math.Min(k0.StartValue.Length, endVal.Length);
            float[] result = new float[n];
            for (int d = 0; d < n; d++)
                result[d] = k0.StartValue[d] + ((endVal[d] - k0.StartValue[d]) * eased);
            return result;
        }
        return Keyframes[^1].StartValue;
    }

    internal static float SolveCubicBezierY(float x, PointF p1, PointF p2)
    {
        if ((p1 == default && p2 == default) || (MathF.Abs(p1.X - p1.Y) < 1e-4f && MathF.Abs(p2.X - p2.Y) < 1e-4f))
            return x;
        float t = x;
        bool converged = false;
        for (int it = 0; it < 8; it++)
        {
            float bx = EvalBezier(t, p1.X, p2.X) - x;
            if (MathF.Abs(bx) < 1e-5f) { converged = true; break; }
            float dx = EvalBezierDeriv(t, p1.X, p2.X);
            if (MathF.Abs(dx) < 1e-5f) break;
            float next = t - (bx / dx);
            if (next < 0f || next > 1f) break;
            t = next;
        }
        if (!converged)
        {
            float lo = 0f, hi = 1f;
            t = x;
            for (int it = 0; it < 12; it++)
            {
                float bx = EvalBezier(t, p1.X, p2.X) - x;
                if (MathF.Abs(bx) < 1e-5f) break;
                if (bx < 0f) lo = t; else hi = t;
                t = (lo + hi) * 0.5f;
            }
        }
        // Do NOT clamp Y to [0,1] — preserve overshoot and anticipation curves
        return EvalBezier(t, p1.Y, p2.Y);
    }

    private static float EvalBezier(float t, float p1, float p2)
    {
        float u = 1f - t;
        return (3f * u * u * t * p1) + (3f * u * t * t * p2) + (t * t * t);
    }

    private static float EvalBezierDeriv(float t, float p1, float p2)
    {
        float u = 1f - t;
        return (3f * u * u * p1) + (6f * u * t * (p2 - p1)) + (3f * t * t * (1f - p2));
    }
}

public sealed class LottieTransform
{
    public LottieAnimatedProperty AnchorPoint { get; init; } = Static([0f, 0f]);
    public LottieAnimatedProperty Position { get; init; } = Static([0f, 0f]);
    public LottieAnimatedProperty Scale { get; init; } = Static([100f, 100f]);
    public LottieAnimatedProperty Rotation { get; init; } = Static([0f]);
    public LottieAnimatedProperty RotationX { get; init; } = Static([0f]);
    public LottieAnimatedProperty RotationY { get; init; } = Static([0f]);
    public LottieAnimatedProperty Orientation { get; init; } = Static([0f, 0f, 0f]);
    public LottieAnimatedProperty Opacity { get; init; } = Static([100f]);
    public bool HasExplicitAnchor { get; init; }

    internal static LottieAnimatedProperty Static(float[] v) => new() { IsAnimated = false, StaticValue = v };
}

public abstract class LottieShapeItem
{
    public string Type { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public bool Hidden { get; init; }
}

public sealed class LottieGroupShape : LottieShapeItem
{
    public List<LottieShapeItem> Items { get; } = [];
    public LottieTransform Transform { get; set; } = new();
}

public sealed class LottieRectShape : LottieShapeItem
{
    public LottieAnimatedProperty Position { get; init; } = LottieTransform.Static([0f, 0f]);
    public LottieAnimatedProperty Size { get; init; } = LottieTransform.Static([100f, 100f]);
    public LottieAnimatedProperty Roundness { get; init; } = LottieTransform.Static([0f]);
}

public sealed class LottieEllipseShape : LottieShapeItem
{
    public LottieAnimatedProperty Position { get; init; } = LottieTransform.Static([0f, 0f]);
    public LottieAnimatedProperty Size { get; init; } = LottieTransform.Static([100f, 100f]);
}

public sealed class LottiePolystarShape : LottieShapeItem
{
    public int StarType { get; init; } = 1; // 1=Star, 2=Polygon
    public LottieAnimatedProperty Position { get; init; } = LottieTransform.Static([0f, 0f]);
    public LottieAnimatedProperty Points { get; init; } = LottieTransform.Static([5f]);
    public LottieAnimatedProperty OuterRadius { get; init; } = LottieTransform.Static([50f]);
    public LottieAnimatedProperty InnerRadius { get; init; } = LottieTransform.Static([25f]);
    public LottieAnimatedProperty Rotation { get; init; } = LottieTransform.Static([0f]);
}

public sealed record LottieBezierPath(PointF[] Vertices, PointF[] InTangents, PointF[] OutTangents, bool Closed);

public sealed record LottiePathKeyframe(
    float Time,
    LottieBezierPath Path,
    LottieBezierPath? EndPath = null,
    PointF OutTangent = default,
    PointF InTangent = default,
    bool Hold = false);

public sealed class LottiePathShape : LottieShapeItem
{
    public LottieBezierPath? StaticPath { get; init; }
    public List<LottiePathKeyframe> PathKeyframes { get; } = [];
}

public sealed class LottieFillShape : LottieShapeItem
{
    public LottieAnimatedProperty Color { get; init; } = LottieTransform.Static([1f, 1f, 1f, 1f]);
    public LottieAnimatedProperty Opacity { get; init; } = LottieTransform.Static([100f]);
    public int FillRule { get; init; } = 1; // 1=nonzero, 2=evenodd
}

public sealed class LottieStrokeShape : LottieShapeItem
{
    public LottieAnimatedProperty Color { get; init; } = LottieTransform.Static([0f, 0f, 0f, 1f]);
    public LottieAnimatedProperty Opacity { get; init; } = LottieTransform.Static([100f]);
    public LottieAnimatedProperty Width { get; init; } = LottieTransform.Static([2f]);
    public StrokeCap LineCap { get; init; } = StrokeCap.Round;
    public StrokeJoin LineJoin { get; init; } = StrokeJoin.Round;
}

public sealed class LottieTrimShape : LottieShapeItem
{
    public LottieAnimatedProperty Start { get; init; } = LottieTransform.Static([0f]);
    public LottieAnimatedProperty End { get; init; } = LottieTransform.Static([100f]);
    public LottieAnimatedProperty Offset { get; init; } = LottieTransform.Static([0f]);
    public int TrimMode { get; init; } = 1; // 1=Simultaneously, 2=Individually
}

public sealed class LottieLayer
{
    public int Index { get; init; }
    public int? ParentIndex { get; init; }
    public string Name { get; init; } = string.Empty;
    public LottieLayerType LayerType { get; init; }
    public float InPoint { get; init; }
    public float OutPoint { get; init; }
    public float StartTime { get; init; }
    public float TimeStretch { get; init; } = 1f;
    public LottieAnimatedProperty? TimeRemap { get; init; }
    public int CompWidth { get; init; }
    public int CompHeight { get; init; }
    public bool Hidden { get; init; }
    public string? RefId { get; init; }
    public Color SolidColor { get; init; } = Color.Transparent;
    public int SolidWidth { get; init; }
    public int SolidHeight { get; init; }
    public LottieTransform Transform { get; init; } = new();
    public List<LottieShapeItem> Shapes { get; } = [];
    public LottieTextDocument? TextDocument { get; init; }
    public List<LottieMask> Masks { get; } = [];
    public LottieTrackMatteType TrackMatteType { get; init; }
    public int? MatteParentIndex { get; init; }
    public bool IsTrackMatteSource { get; init; }
    public bool Is3D { get; init; }
    public float CameraPerspective { get; init; }
    public LottieAnimatedProperty? CameraPerspectiveProp { get; init; }
    public bool AutoOrient { get; init; }
}

/// <summary>純託管 NativeAOT-Safe Bodymovin Lottie JSON 動畫解析器。</summary>
public sealed partial class LottieAnimation
{
    public float FrameRate { get; }
    public float InPoint { get; }
    public float OutPoint { get; }
    public int Width { get; }
    public int Height { get; }
    public string Name { get; }
    public float DurationSeconds => FrameRate > 0f ? MathF.Max(0f, (OutPoint - InPoint) / FrameRate) : 0f;
    public IReadOnlyList<LottieLayer> Layers { get; }
    public IReadOnlyDictionary<string, IReadOnlyList<LottieLayer>> PrecompAssets { get; }
    public IReadOnlyDictionary<string, Morion.Graphics.Imaging.RgbaImage> ImageAssets { get; }

    private LottieAnimation(
        float fr, float ip, float op, int w, int h, string name,
        List<LottieLayer> layers,
        Dictionary<string, IReadOnlyList<LottieLayer>> precomps,
        Dictionary<string, Morion.Graphics.Imaging.RgbaImage> images)
    {
        FrameRate = fr; InPoint = ip; OutPoint = op; Width = w; Height = h; Name = name;
        Layers = layers; PrecompAssets = precomps; ImageAssets = images;
    }

    public static LottieAnimation Parse(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        float fr = ReadFloat(root, "fr", 30f);
        float ip = ReadFloat(root, "ip", 0f);
        float op = ReadFloat(root, "op", 60f);
        int w = ReadInt(root, "w", 512);
        int h = ReadInt(root, "h", 512);
        string name = root.TryGetProperty("nm", out JsonElement nm) ? nm.GetString() ?? "" : "";

        var precomps = new Dictionary<string, IReadOnlyList<LottieLayer>>(StringComparer.Ordinal);
        var images = new Dictionary<string, Morion.Graphics.Imaging.RgbaImage>(StringComparer.Ordinal);
        if (root.TryGetProperty("assets", out JsonElement assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement asset in assets.EnumerateArray())
            {
                if (!asset.TryGetProperty("id", out JsonElement idEl)) continue;
                string? aid = idEl.GetString();
                if (string.IsNullOrEmpty(aid)) continue;

                if (asset.TryGetProperty("layers", out JsonElement subLayers) && subLayers.ValueKind == JsonValueKind.Array)
                {
                    precomps[aid] = ParseLayers(subLayers);
                }
                else if (asset.TryGetProperty("p", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.String)
                {
                    string? src = pEl.GetString();
                    if (!string.IsNullOrEmpty(src) && src.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
                    {
                        int comma = src.IndexOf(',');
                        if (comma > 0 && src.AsSpan(0, comma).Contains(";base64", StringComparison.OrdinalIgnoreCase))
                        {
                            ReadOnlySpan<char> b64 = src.AsSpan(comma + 1).Trim();
                            int maxLen = ((b64.Length + 3) / 4) * 3;
                            if (maxLen > 0 && maxLen <= 64 * 1024 * 1024)
                            {
                                byte[] rented = System.Buffers.ArrayPool<byte>.Shared.Rent(maxLen);
                                try
                                {
                                    if (Convert.TryFromBase64Chars(b64, rented.AsSpan(0, maxLen), out int written)
                                        && Morion.Graphics.Imaging.ImageCodec.TryDecode(rented.AsSpan(0, written), out Morion.Graphics.Imaging.RgbaImage? img, out _)
                                        && img is not null)
                                    {
                                        images[aid] = img;
                                    }
                                }
                                finally
                                {
                                    System.Buffers.ArrayPool<byte>.Shared.Return(rented, clearArray: false);
                                }
                            }
                        }
                    }
                }
            }
        }

        List<LottieLayer> layers = root.TryGetProperty("layers", out JsonElement layersEl) && layersEl.ValueKind == JsonValueKind.Array
            ? ParseLayers(layersEl)
            : [];
        return new LottieAnimation(fr, ip, op, w, h, name, layers, precomps, images);
    }

    private static List<LottieLayer> ParseLayers(JsonElement arr)
    {
        var list = new List<LottieLayer>();
        foreach (JsonElement l in arr.EnumerateArray())
        {
            Color sc = l.TryGetProperty("sc", out JsonElement scEl) && Color.TryParseHex(scEl.GetString(), out Color parsed) ? parsed : Color.Transparent;
            var layer = new LottieLayer
            {
                Index = ReadInt(l, "ind", 0),
                ParentIndex = l.TryGetProperty("parent", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.Number ? pEl.GetInt32() : null,
                Name = l.TryGetProperty("nm", out JsonElement nm) ? nm.GetString() ?? "" : "",
                LayerType = (LottieLayerType)ReadInt(l, "ty", 4),
                InPoint = ReadFloat(l, "ip", 0f),
                OutPoint = ReadFloat(l, "op", 1000f),
                StartTime = ReadFloat(l, "st", 0f),
                TimeStretch = ReadFloat(l, "sr", 1f) is float sr && MathF.Abs(sr) > 1e-4f ? sr : 1f,
                TimeRemap = l.TryGetProperty("tm", out _) ? ParseProp(l, "tm", [0f]) : null,
                CompWidth = ReadInt(l, "w", 0),
                CompHeight = ReadInt(l, "h", 0),
                Hidden = l.TryGetProperty("hd", out JsonElement hd) && hd.ValueKind == JsonValueKind.True,
                RefId = l.TryGetProperty("refId", out JsonElement rEl) ? rEl.GetString() : null,
                SolidColor = sc,
                SolidWidth = ReadInt(l, "sw", 100),
                SolidHeight = ReadInt(l, "sh", 100),
                Transform = l.TryGetProperty("ks", out JsonElement ks) ? ParseTransform(ks) : new LottieTransform(),
                TextDocument = ParseTextDocument(l),
                TrackMatteType = (LottieTrackMatteType)Math.Clamp(ReadInt(l, "tt", 0), 0, 4),
                MatteParentIndex = l.TryGetProperty("tp", out JsonElement tpEl) && tpEl.ValueKind == JsonValueKind.Number ? tpEl.GetInt32() : null,
                IsTrackMatteSource = ReadInt(l, "td", 0) != 0,
                Is3D = ReadInt(l, "ddd", 0) != 0,
                CameraPerspective = ReadFloat(l, "pe", 0f),
                CameraPerspectiveProp = l.TryGetProperty("pe", out JsonElement peEl) && peEl.ValueKind == JsonValueKind.Object ? ParseProp(l, "pe", [800f]) : null,
                AutoOrient = ReadInt(l, "ao", 0) != 0
            };
            if (l.TryGetProperty("masksProperties", out JsonElement masks) && masks.ValueKind == JsonValueKind.Array)
                ParseMasks(masks, layer.Masks);
            if (l.TryGetProperty("shapes", out JsonElement shapes) && shapes.ValueKind == JsonValueKind.Array)
                ParseShapeItems(shapes, layer.Shapes);
            list.Add(layer);
        }
        return list;
    }

    private static void ParseShapeItems(JsonElement arr, List<LottieShapeItem> output)
    {
        foreach (JsonElement el in arr.EnumerateArray())
        {
            string ty = el.TryGetProperty("ty", out JsonElement tyEl) ? tyEl.GetString() ?? "" : "";
            string nm = el.TryGetProperty("nm", out JsonElement nmEl) ? nmEl.GetString() ?? "" : "";
            bool hd = el.TryGetProperty("hd", out JsonElement hdEl) && hdEl.ValueKind == JsonValueKind.True;
            switch (ty)
            {
                case "gr":
                {
                    var grp = new LottieGroupShape { Type = ty, Name = nm, Hidden = hd };
                    if (el.TryGetProperty("it", out JsonElement it) && it.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement child in it.EnumerateArray())
                        {
                            if (child.TryGetProperty("ty", out JsonElement cty) && cty.GetString() == "tr")
                                grp.Transform = ParseTransform(child);
                        }
                        ParseShapeItems(it, grp.Items);
                    }
                    output.Add(grp);
                    break;
                }
                case "rc":
                    output.Add(new LottieRectShape
                    {
                        Type = ty, Name = nm, Hidden = hd,
                        Position = ParseProp(el, "p", [0f, 0f]),
                        Size = ParseProp(el, "s", [100f, 100f]),
                        Roundness = ParseProp(el, "r", [0f])
                    });
                    break;
                case "el":
                    output.Add(new LottieEllipseShape
                    {
                        Type = ty, Name = nm, Hidden = hd,
                        Position = ParseProp(el, "p", [0f, 0f]),
                        Size = ParseProp(el, "s", [100f, 100f])
                    });
                    break;
                case "sr":
                    output.Add(new LottiePolystarShape
                    {
                        Type = ty, Name = nm, Hidden = hd,
                        StarType = ReadInt(el, "sy", 1),
                        Position = ParseProp(el, "p", [0f, 0f]),
                        Points = ParseProp(el, "pt", [5f]),
                        OuterRadius = ParseProp(el, "or", [50f]),
                        InnerRadius = ParseProp(el, "ir", [25f]),
                        Rotation = ParseProp(el, "r", [0f])
                    });
                    break;
                case "sh":
                    output.Add(ParsePathShape(el, ty, nm, hd));
                    break;
                case "fl":
                    output.Add(new LottieFillShape
                    {
                        Type = ty, Name = nm, Hidden = hd,
                        Color = ParseProp(el, "c", [1f, 1f, 1f, 1f]),
                        Opacity = ParseProp(el, "o", [100f]),
                        FillRule = ReadInt(el, "r", 1)
                    });
                    break;
                case "gf":
                    output.Add(ParseGradientFill(el, ty, nm, hd));
                    break;
                case "st":
                    output.Add(new LottieStrokeShape
                    {
                        Type = ty, Name = nm, Hidden = hd,
                        Color = ParseProp(el, "c", [0f, 0f, 0f, 1f]),
                        Opacity = ParseProp(el, "o", [100f]),
                        Width = ParseProp(el, "w", [2f]),
                        LineCap = ReadInt(el, "lc", 2) switch { 1 => StrokeCap.Butt, 3 => StrokeCap.Square, _ => StrokeCap.Round },
                        LineJoin = ReadInt(el, "lj", 2) switch { 1 => StrokeJoin.Miter, 3 => StrokeJoin.Bevel, _ => StrokeJoin.Round }
                    });
                    break;
                case "gs":
                    output.Add(ParseGradientStroke(el, ty, nm, hd));
                    break;
                case "tm":
                    output.Add(new LottieTrimShape
                    {
                        Type = ty, Name = nm, Hidden = hd,
                        Start = ParseProp(el, "s", [0f]),
                        End = ParseProp(el, "e", [100f]),
                        Offset = ParseProp(el, "o", [0f]),
                        TrimMode = ReadInt(el, "m", 1)
                    });
                    break;
            }
        }
    }

    private static LottiePathShape ParsePathShape(JsonElement el, string ty, string nm, bool hd)
    {
        var shape = new LottiePathShape { Type = ty, Name = nm, Hidden = hd };
        if (!el.TryGetProperty("ks", out JsonElement ks) || !ks.TryGetProperty("k", out JsonElement k)) return shape;
        if (ks.TryGetProperty("a", out JsonElement a) && a.ValueKind == JsonValueKind.Number && a.GetInt32() == 1 && k.ValueKind == JsonValueKind.Array)
        {
            ParsePathKeyframes(k, shape.PathKeyframes);
        }
        else if (k.ValueKind == JsonValueKind.Object)
        {
            return new LottiePathShape { Type = ty, Name = nm, Hidden = hd, StaticPath = ParseBezier(k) };
        }
        return shape;
    }

    private static void ParsePathKeyframes(JsonElement kArr, List<LottiePathKeyframe> output)
    {
        LottieBezierPath? prevEnd = null;
        foreach (JsonElement kf in kArr.EnumerateArray())
        {
            float t = ReadFloat(kf, "t", 0f);
            LottieBezierPath? sPath = kf.TryGetProperty("s", out JsonElement sArr) && sArr.ValueKind == JsonValueKind.Array && sArr.GetArrayLength() > 0
                ? ParseBezier(sArr[0])
                : prevEnd;
            LottieBezierPath? ePath = kf.TryGetProperty("e", out JsonElement eArr) && eArr.ValueKind == JsonValueKind.Array && eArr.GetArrayLength() > 0
                ? ParseBezier(eArr[0])
                : null;
            bool hold = kf.TryGetProperty("h", out JsonElement hEl) && hEl.ValueKind == JsonValueKind.Number && hEl.GetInt32() == 1;
            PointF oTan = ReadTangentPoint(kf, "o");
            PointF iTan = ReadTangentPoint(kf, "i");
            if (sPath is not null)
                output.Add(new LottiePathKeyframe(t, sPath, ePath, oTan, iTan, hold));
            prevEnd = ePath ?? sPath;
        }
    }

    private static LottieBezierPath ParseBezier(JsonElement obj)
    {
        PointF[] v = ReadPointArray(obj, "v");
        PointF[] i = ReadPointArray(obj, "i");
        PointF[] o = ReadPointArray(obj, "o");
        bool closed = obj.TryGetProperty("c", out JsonElement c) && c.ValueKind == JsonValueKind.True;
        return new LottieBezierPath(v, i, o, closed);
    }

    private static PointF[] ReadPointArray(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out JsonElement arr) || arr.ValueKind != JsonValueKind.Array) return [];
        var list = new PointF[arr.GetArrayLength()];
        int idx = 0;
        foreach (JsonElement pt in arr.EnumerateArray())
        {
            if (pt.ValueKind == JsonValueKind.Array && pt.GetArrayLength() >= 2)
                list[idx] = new PointF((float)pt[0].GetDouble(), (float)pt[1].GetDouble());
            idx++;
        }
        return list;
    }

    private static LottieTransform ParseTransform(JsonElement ks)
    {
        LottieAnimatedProperty posProp = ks.TryGetProperty("p", out JsonElement pEl) && pEl.TryGetProperty("s", out JsonElement sEl) &&
            (sEl.ValueKind == JsonValueKind.True || (sEl.ValueKind == JsonValueKind.Number && sEl.GetInt32() == 1))
            ? ParseSplitPosition(pEl)
            : ParseProp(ks, "p", [0f, 0f]);

        LottieAnimatedProperty rzProp = ks.TryGetProperty("rz", out _)
            ? ParseProp(ks, "rz", [0f])
            : ParseProp(ks, "r", [0f]);

        return new LottieTransform
        {
            AnchorPoint = ParseProp(ks, "a", [0f, 0f]),
            HasExplicitAnchor = ks.TryGetProperty("a", out _),
            Position = posProp,
            Scale = ParseProp(ks, "s", [100f, 100f]),
            Rotation = rzProp,
            RotationX = ParseProp(ks, "rx", [0f]),
            RotationY = ParseProp(ks, "ry", [0f]),
            Orientation = ParseProp(ks, "or", [0f, 0f, 0f]),
            Opacity = ParseProp(ks, "o", [100f])
        };
    }

    private static LottieAnimatedProperty ParseSplitPosition(JsonElement pEl)
    {
        LottieAnimatedProperty px = ParseProp(pEl, "x", [0f]);
        LottieAnimatedProperty py = ParseProp(pEl, "y", [0f]);
        LottieAnimatedProperty pz = ParseProp(pEl, "z", [0f]);
        bool anyExpr = px.CompiledExpression is not null || py.CompiledExpression is not null || pz.CompiledExpression is not null;
        bool anyAnim = px.IsAnimated || py.IsAnimated || pz.IsAnimated;
        if (!anyAnim && !anyExpr)
        {
            return LottieTransform.Static([
                px.StaticValue.Length > 0 ? px.StaticValue[0] : 0f,
                py.StaticValue.Length > 0 ? py.StaticValue[0] : 0f,
                pz.StaticValue.Length > 0 ? pz.StaticValue[0] : 0f]);
        }

        // Preserve per-axis bezier easing, hold flags, and expressions
        return new LottieAnimatedProperty
        {
            IsAnimated = anyAnim,
            StaticValue = [px.EvaluateRawScalar(0f), py.EvaluateRawScalar(0f), pz.EvaluateRawScalar(0f)],
            SplitAxes = [px, py, pz]
        };
    }

    private static LottieAnimatedProperty ParseProp(JsonElement parent, string name, float[] fallback)
    {
        if (!parent.TryGetProperty(name, out JsonElement prop)) return LottieTransform.Static(fallback);
        string? expr = prop.TryGetProperty("x", out JsonElement xEl) && xEl.ValueKind == JsonValueKind.String ? xEl.GetString() : null;
        _ = LottieExpressionParser.TryParse(expr, out LottieExpressionProgram? compiledExpr);

        bool anim = prop.TryGetProperty("a", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.Number && aEl.GetInt32() == 1;
        if (!prop.TryGetProperty("k", out JsonElement kEl))
        {
            return new LottieAnimatedProperty { IsAnimated = false, StaticValue = fallback, Expression = expr, CompiledExpression = compiledExpr };
        }

        if (!anim)
        {
            return new LottieAnimatedProperty
            {
                IsAnimated = false,
                StaticValue = ReadFloatArray(kEl, fallback),
                Expression = expr,
                CompiledExpression = compiledExpr
            };
        }
        var res = new LottieAnimatedProperty { IsAnimated = true, StaticValue = fallback, Expression = expr, CompiledExpression = compiledExpr };
        if (kEl.ValueKind == JsonValueKind.Array)
        {
            float[]? prevEndVal = null;
            foreach (JsonElement kf in kEl.EnumerateArray())
            {
                float t = ReadFloat(kf, "t", 0f);
                float[] sVal = kf.TryGetProperty("s", out JsonElement sEl)
                    ? ReadFloatArray(sEl, prevEndVal ?? fallback)
                    : (prevEndVal ?? fallback);
                float[]? eVal = kf.TryGetProperty("e", out JsonElement eEl) ? ReadFloatArray(eEl, sVal) : null;
                bool hold = kf.TryGetProperty("h", out JsonElement hEl) && hEl.ValueKind == JsonValueKind.Number && hEl.GetInt32() == 1;
                PointF oTan = ReadTangentPoint(kf, "o");
                PointF iTan = ReadTangentPoint(kf, "i");
                res.Keyframes.Add(new LottieKeyframe(t, sVal, eVal, oTan, iTan, hold));
                prevEndVal = eVal ?? sVal;
            }
        }
        return res;
    }

    private static PointF ReadTangentPoint(JsonElement kf, string prop)
    {
        if (!kf.TryGetProperty(prop, out JsonElement obj) || obj.ValueKind != JsonValueKind.Object) return default;
        float x = obj.TryGetProperty("x", out JsonElement xEl) ? ReadFirstFloat(xEl, 0f) : 0f;
        float y = obj.TryGetProperty("y", out JsonElement yEl) ? ReadFirstFloat(yEl, 0f) : 0f;
        return new PointF(x, y);
    }

    private static float ReadFirstFloat(JsonElement el, float fb) =>
        el.ValueKind == JsonValueKind.Array && el.GetArrayLength() > 0 ? (float)el[0].GetDouble()
        : el.ValueKind == JsonValueKind.Number ? (float)el.GetDouble() : fb;

    private static float[] ReadFloatArray(JsonElement el, float[] fallback)
    {
        if (el.ValueKind == JsonValueKind.Number) return [(float)el.GetDouble()];
        if (el.ValueKind != JsonValueKind.Array) return fallback;
        var arr = new float[el.GetArrayLength()];
        int i = 0;
        foreach (JsonElement v in el.EnumerateArray()) arr[i++] = (float)v.GetDouble();
        return arr;
    }

    private static float ReadFloat(JsonElement obj, string key, float fb) =>
        obj.TryGetProperty(key, out JsonElement el) && el.ValueKind == JsonValueKind.Number ? (float)el.GetDouble() : fb;

    private static int ReadInt(JsonElement obj, string key, int fb) =>
        obj.TryGetProperty(key, out JsonElement el) && el.ValueKind == JsonValueKind.Number ? el.GetInt32() : fb;
}
