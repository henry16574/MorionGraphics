using System.Globalization;
using Morion.Graphics.Drawing;
using Morion.Graphics.Filters;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;
using Morion.Graphics.Typography;

namespace Morion.Graphics.Vectors;

/// <summary>將已解析的 <see cref="SvgDocument"/> DOM 樹完整渲染至 <see cref="FrameCanvas"/> 或 <see cref="RgbaImage"/>。</summary>
public static class SvgDocumentRenderer
{
    private readonly record struct InheritedStyle(
        string? Fill,
        string? Stroke,
        float StrokeWidth,
        float Opacity,
        float FillOpacity,
        float StrokeOpacity,
        PathFillType FillRule,
        StrokeCap Cap,
        StrokeJoin Join,
        float[]? DashArray,
        float FontSize,
        string FontFamily);

    public static RgbaImage RenderToImage(SvgDocument doc, int width = 0, int height = 0)
    {
        ArgumentNullException.ThrowIfNull(doc);
        int w = width > 0 ? width : Math.Clamp((int)MathF.Ceiling(doc.Width), 1, 4096);
        int h = height > 0 ? height : Math.Clamp((int)MathF.Ceiling(doc.Height), 1, 4096);
        using GraphicsSurface surface = GraphicsSurface.Create(w, h, useHardware: false);
        FrameCanvas canvas = surface.BeginFrame();
        try
        {
            canvas.Clear(Color.Transparent);
            Render(doc, ref canvas, new RectF(0f, 0f, w, h));
        }
        finally
        {
            canvas.Dispose();
        }
        byte[] rgba = new byte[w * h * 4];
        surface.TryCopyRgba(rgba);
        return new RgbaImage(w, h, rgba, hasNonOpaqueAlpha: true);
    }

    public static void Render(SvgDocument doc, ref FrameCanvas canvas, RectF? targetBounds = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        RectF target = targetBounds ?? new RectF(0f, 0f, doc.Width, doc.Height);
        RectF vb = doc.ViewBox;
        float sx = target.Width / MathF.Max(1e-4f, vb.Width);
        float sy = target.Height / MathF.Max(1e-4f, vb.Height);
        float uniform = MathF.Min(sx, sy);
        float ox = target.X + ((target.Width - (vb.Width * uniform)) * 0.5f) - (vb.X * uniform);
        float oy = target.Y + ((target.Height - (vb.Height * uniform)) * 0.5f) - (vb.Y * uniform);
        Transform2D viewXf = new(uniform, 0f, 0f, uniform, ox, oy);

        var rootStyle = new InheritedStyle(
            Fill: "#000000", Stroke: "none", StrokeWidth: 1f, Opacity: 1f, FillOpacity: 1f, StrokeOpacity: 1f,
            FillRule: PathFillType.Winding, Cap: StrokeCap.Butt, Join: StrokeJoin.Miter, DashArray: null,
            FontSize: 16f, FontFamily: "Segoe UI");

        using FrameCanvas.TransformScope _ = canvas.Transform(viewXf);
        RenderNode(doc, doc.Root, in rootStyle, ref canvas, Transform2D.Identity, depth: 0, activeRefs: new HashSet<string>(StringComparer.Ordinal), skipMask: false);
    }

    private const int MaxSvgRecursionDepth = 32;

    private static void RenderNode(
        SvgDocument doc, SvgElementNode node, in InheritedStyle parentStyle, ref FrameCanvas canvas,
        Transform2D currentCtm, int depth = 0, HashSet<string>? activeRefs = null, bool skipMask = false)
    {
        if (depth > MaxSvgRecursionDepth) return;
        if (node.Tag is "defs" or "title" or "desc" or "linearGradient" or "radialGradient" or "clipPath" or "mask" or "symbol" or "style" or "filter" or "pattern")
            return;
        if ((doc.ResolveAttributeWithCss(node, "display") ?? "").Equals("none", StringComparison.OrdinalIgnoreCase))
            return;

        InheritedStyle style = MergeStyle(doc, in parentStyle, node);
        Transform2D? localXf = node.Attributes.TryGetValue("transform", out string? xfStr) ? ParseTransformList(xfStr) : null;
        string? clipAttr = doc.ResolveAttributeWithCss(node, "clip-path");
        string? filterAttr = doc.ResolveAttributeWithCss(node, "filter");
        string? maskAttr = skipMask ? null : doc.ResolveAttributeWithCss(node, "mask");
        VectorPath? clipPath = ResolveReferencedPath(doc, clipAttr);
        ImageFilter? nodeFilter = ResolveImageFilter(doc, filterAttr);
        SvgElementNode? maskNode = skipMask ? null : ResolveMaskNode(doc, maskAttr);

        if (maskNode is not null)
        {
            string? maskKey = maskAttr is not null ? $"mask:{maskAttr}" : null;
            if (maskKey is not null && activeRefs is not null && !activeRefs.Add(maskKey)) return;
            try
            {
                RenderMaskedNode(doc, node, maskNode, in parentStyle, ref canvas, currentCtm, depth + 1, activeRefs);
            }
            finally
            {
                if (maskKey is not null) activeRefs?.Remove(maskKey);
            }
            return;
        }

        Transform2D nextCtm = localXf.HasValue ? Transform2D.Multiply(localXf.Value, currentCtm) : currentCtm;
        using FrameCanvas.TransformScope tScope = localXf.HasValue ? canvas.Transform(localXf.Value) : default;
        using FrameCanvas.LayerScope oLayer = style.Opacity < 0.999f ? canvas.SaveLayer(paint: new LayerPaint { Opacity = style.Opacity }) : default;
        using FrameCanvas.ClipScope cScope = clipPath is not null ? canvas.ClipPath(clipPath) : default;
        using FrameCanvas.LayerScope fLayer = nodeFilter is not null ? canvas.SaveLayer(paint: new LayerPaint { ImageFilter = nodeFilter }) : default;

        switch (node.Tag)
        {
            case "svg":
            case "g":
                foreach (SvgElementNode child in node.Children)
                    RenderNode(doc, child, in style, ref canvas, nextCtm, depth + 1, activeRefs, skipMask: false);
                break;

            case "use":
            {
                string? href = node.Attributes.GetValueOrDefault("href") ?? node.Attributes.GetValueOrDefault("xlink:href");
                float ux = SvgDocument.ParseFloat(node.Attributes.GetValueOrDefault("x"), 0f);
                float uy = SvgDocument.ParseFloat(node.Attributes.GetValueOrDefault("y"), 0f);
                if (!string.IsNullOrEmpty(href) && href.StartsWith('#') && doc.ElementsById.TryGetValue(href[1..], out SvgElementNode? targetNode))
                {
                    string useKey = $"use:{href[1..]}";
                    if (activeRefs is not null && !activeRefs.Add(useKey)) break;
                    try
                    {
                        Transform2D useXf = Transform2D.CreateTranslation(ux, uy);
                        Transform2D useCtm = Transform2D.Multiply(in useXf, in nextCtm);
                        using FrameCanvas.TransformScope _ = canvas.Translate(ux, uy);
                        if (targetNode.Tag.Equals("symbol", StringComparison.OrdinalIgnoreCase))
                        {
                            foreach (SvgElementNode symChild in targetNode.Children)
                                RenderNode(doc, symChild, in style, ref canvas, useCtm, depth + 1, activeRefs, skipMask: false);
                        }
                        else
                        {
                            RenderNode(doc, targetNode, in style, ref canvas, useCtm, depth + 1, activeRefs, skipMask: false);
                        }
                    }
                    finally
                    {
                        activeRefs?.Remove(useKey);
                    }
                }
                break;
            }

            case "text":
                if (!string.IsNullOrEmpty(node.TextContent) && TryResolveFillColor(in style, out Color tc))
                {
                    float tx = SvgDocument.ParseLength(node.Attributes.GetValueOrDefault("x"), 0f);
                    float ty = SvgDocument.ParseLength(node.Attributes.GetValueOrDefault("y"), style.FontSize);
                    var ts = new TextStyle(style.FontFamily, style.FontSize, tc.ScaleAlpha(style.FillOpacity));
                    canvas.DrawText(node.TextContent.Trim(), new RectF(tx, ty - style.FontSize, 2000f, style.FontSize * 1.5f), in ts);
                }
                break;

            default:
            {
                VectorPath? shapePath = BuildShapePath(node, style.FillRule);
                if (shapePath is not null && !shapePath.IsEmpty)
                {
                    DrawStyledPath(doc, shapePath, in style, ref canvas, depth, activeRefs);
                }
                break;
            }
        }
    }

    private static void DrawStyledPath(
        SvgDocument doc, VectorPath path, in InheritedStyle style, ref FrameCanvas canvas,
        int depth, HashSet<string>? activeRefs)
    {
        if (!string.IsNullOrEmpty(style.Fill) && !style.Fill.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            Paint? fillPaint = CreatePaintFromRefOrColor(doc, style.Fill, path.ComputeTightBounds(), style.FillOpacity, isStroke: false, in style, depth, activeRefs);
            if (fillPaint is not null) canvas.DrawPath(path, fillPaint);
        }
        if (!string.IsNullOrEmpty(style.Stroke) && !style.Stroke.Equals("none", StringComparison.OrdinalIgnoreCase) && style.StrokeWidth > 0f)
        {
            Paint? strokePaint = CreatePaintFromRefOrColor(doc, style.Stroke, path.ComputeTightBounds(), style.StrokeOpacity, isStroke: true, in style, depth, activeRefs);
            if (strokePaint is not null) canvas.DrawPath(path, strokePaint);
        }
    }

    private static Paint? CreatePaintFromRefOrColor(
        SvgDocument doc, string spec, RectF shapeBounds, float opacity, bool isStroke, in InheritedStyle style,
        int depth, HashSet<string>? activeRefs)
    {
        Shader? shader = null;
        Color baseColor = Color.Black;
        if (spec.StartsWith("url(#", StringComparison.OrdinalIgnoreCase) && spec.EndsWith(')'))
        {
            string id = spec[5..^1];
            if (doc.Gradients.TryGetValue(id, out SvgGradientDef? grad) && grad.Stops.Count > 0)
            {
                if (grad.IsRadial)
                {
                    float cx = grad.UserSpaceOnUse ? grad.Cx : shapeBounds.X + (grad.Cx * shapeBounds.Width);
                    float cy = grad.UserSpaceOnUse ? grad.Cy : shapeBounds.Y + (grad.Cy * shapeBounds.Height);
                    float r = grad.UserSpaceOnUse ? grad.R : grad.R * MathF.Max(shapeBounds.Width, shapeBounds.Height);
                    shader = new RadialGradientShader(new PointF(cx, cy), MathF.Max(1f, r), [.. grad.Stops], grad.SpreadMethod, grad.GradientTransform);
                }
                else
                {
                    float x1 = grad.UserSpaceOnUse ? grad.X1 : shapeBounds.X + (grad.X1 * shapeBounds.Width);
                    float y1 = grad.UserSpaceOnUse ? grad.Y1 : shapeBounds.Y + (grad.Y1 * shapeBounds.Height);
                    float x2 = grad.UserSpaceOnUse ? grad.X2 : shapeBounds.X + (grad.X2 * shapeBounds.Width);
                    float y2 = grad.UserSpaceOnUse ? grad.Y2 : shapeBounds.Y + (grad.Y2 * shapeBounds.Height);
                    shader = new LinearGradientShader(new PointF(x1, y1), new PointF(x2, y2), [.. grad.Stops], grad.SpreadMethod, grad.GradientTransform);
                }
            }
            else if (doc.Patterns.TryGetValue(id, out SvgPatternDef? pat))
            {
                string patKey = $"pattern:{id}";
                if (depth > MaxSvgRecursionDepth || (activeRefs is not null && !activeRefs.Add(patKey)))
                    return null;
                try
                {
                    float tileW = pat.UserSpaceOnUse ? pat.Width : pat.Width * MathF.Max(1e-3f, shapeBounds.Width);
                    float tileH = pat.UserSpaceOnUse ? pat.Height : pat.Height * MathF.Max(1e-3f, shapeBounds.Height);
                    float tileX = pat.UserSpaceOnUse ? pat.X : shapeBounds.X + (pat.X * shapeBounds.Width);
                    float tileY = pat.UserSpaceOnUse ? pat.Y : shapeBounds.Y + (pat.Y * shapeBounds.Height);
                    int pw = Math.Clamp((int)MathF.Ceiling(tileW), 1, 512);
                    int ph = Math.Clamp((int)MathF.Ceiling(tileH), 1, 512);
                    using GraphicsSurface patSurf = GraphicsSurface.CreateSoftware(pw, ph);
                    FrameCanvas pc = patSurf.BeginFrame();
                    try
                    {
                        pc.Clear(Color.Transparent);
                        float sx = pw / MathF.Max(1e-3f, tileW);
                        float sy = ph / MathF.Max(1e-3f, tileH);
                        using FrameCanvas.TransformScope _ = (MathF.Abs(sx - 1f) > 1e-3f || MathF.Abs(sy - 1f) > 1e-3f)
                            ? pc.Scale(sx, sy)
                            : default;
                        var baseStyle = new InheritedStyle("#000000", "none", 1f, 1f, 1f, 1f, PathFillType.Winding, StrokeCap.Butt, StrokeJoin.Miter, null, 14f, "Segoe UI");
                        foreach (SvgElementNode child in pat.Element.Children)
                            RenderNode(doc, child, in baseStyle, ref pc, Transform2D.Identity, depth + 1, activeRefs, skipMask: false);
                    }
                    finally { pc.Dispose(); }
                    byte[] pBytes = new byte[pw * ph * 4];
                    patSurf.TryCopyRgba(pBytes);
                    Transform2D patMatrix = Transform2D.Multiply(
                        Transform2D.CreateScale(tileW / pw, tileH / ph),
                        Transform2D.CreateTranslation(tileX, tileY));
                    shader = new ImagePatternShader(new RgbaImage(pw, ph, pBytes, true), TileMode.Repeat, TileMode.Repeat, SamplingOptions.Bilinear, patMatrix);
                }
                finally
                {
                    activeRefs?.Remove(patKey);
                }
            }
            else return null;
        }
        else if (SvgDocument.TryParseSvgColor(spec, out Color parsed))
        {
            baseColor = parsed.ScaleAlpha(opacity);
        }
        else return null;

        return new Paint
        {
            Color = shader is null ? baseColor : Color.White.ScaleAlpha(opacity),
            Shader = shader,
            IsStroke = isStroke,
            StrokeWidth = style.StrokeWidth,
            StrokeCap = style.Cap,
            StrokeJoin = style.Join,
            PathEffect = isStroke && style.DashArray is { Length: > 0 } ? new DashPathEffect(style.DashArray) : null,
            Antialias = true
        };
    }

    private static VectorPath? BuildShapePath(SvgElementNode node, PathFillType fillRule)
    {
        var path = new VectorPath { FillType = fillRule };
        switch (node.Tag)
        {
            case "path":
                if (node.Attributes.TryGetValue("d", out string? d))
                {
                    VectorPath parsed = SvgPathParser.ParsePath(d);
                    parsed.FillType = fillRule;
                    return parsed;
                }
                return null;
            case "rect":
            {
                float x = SvgDocument.ParseLength(node.Attributes.GetValueOrDefault("x"), 0f);
                float y = SvgDocument.ParseLength(node.Attributes.GetValueOrDefault("y"), 0f);
                float w = SvgDocument.ParseLength(node.Attributes.GetValueOrDefault("width"), 0f);
                float h = SvgDocument.ParseLength(node.Attributes.GetValueOrDefault("height"), 0f);
                bool hasRx = node.Attributes.TryGetValue("rx", out string? rxRaw);
                bool hasRy = node.Attributes.TryGetValue("ry", out string? ryRaw);
                float rx = hasRx ? SvgDocument.ParseLength(rxRaw, 0f) : (hasRy ? SvgDocument.ParseLength(ryRaw, 0f) : 0f);
                float ry = hasRy ? SvgDocument.ParseLength(ryRaw, rx) : rx;
                rx = Math.Clamp(rx, 0f, MathF.Max(0f, w * 0.5f));
                ry = Math.Clamp(ry, 0f, MathF.Max(0f, h * 0.5f));
                if (rx <= 0f || ry <= 0f) path.AddRect(new RectF(x, y, w, h));
                else path.AddRoundRect(new RoundRect(new RectF(x, y, w, h), rx, ry));
                return path;
            }
            case "circle":
            {
                float cx = SvgDocument.ParseLength(node.Attributes.GetValueOrDefault("cx"), 0f);
                float cy = SvgDocument.ParseLength(node.Attributes.GetValueOrDefault("cy"), 0f);
                float r = SvgDocument.ParseLength(node.Attributes.GetValueOrDefault("r"), 0f);
                path.AddCircle(cx, cy, r);
                return path;
            }
            case "ellipse":
            {
                float cx = SvgDocument.ParseLength(node.Attributes.GetValueOrDefault("cx"), 0f);
                float cy = SvgDocument.ParseLength(node.Attributes.GetValueOrDefault("cy"), 0f);
                float rx = SvgDocument.ParseLength(node.Attributes.GetValueOrDefault("rx"), 0f);
                float ry = SvgDocument.ParseLength(node.Attributes.GetValueOrDefault("ry"), 0f);
                path.AddOval(new RectF(cx - rx, cy - ry, rx * 2f, ry * 2f));
                return path;
            }
            case "line":
            {
                float x1 = SvgDocument.ParseLength(node.Attributes.GetValueOrDefault("x1"), 0f);
                float y1 = SvgDocument.ParseLength(node.Attributes.GetValueOrDefault("y1"), 0f);
                float x2 = SvgDocument.ParseLength(node.Attributes.GetValueOrDefault("x2"), 0f);
                float y2 = SvgDocument.ParseLength(node.Attributes.GetValueOrDefault("y2"), 0f);
                path.MoveTo(x1, y1); path.LineTo(x2, y2);
                return path;
            }
            case "polyline" or "polygon":
                if (node.Attributes.TryGetValue("points", out string? rawPts))
                {
                    List<PointF> pts = ParsePointList(rawPts);
                    if (pts.Count >= 2)
                    {
                        path.AddPolygon([.. pts], close: node.Tag == "polygon");
                        return path;
                    }
                }
                return null;
            default:
                return null;
        }
    }

    private static SvgElementNode? ResolveMaskNode(SvgDocument doc, string? attr)
    {
        if (string.IsNullOrWhiteSpace(attr) || !attr.StartsWith("url(#", StringComparison.OrdinalIgnoreCase) || !attr.EndsWith(')'))
            return null;
        string id = attr[5..^1];
        return doc.ElementsById.TryGetValue(id, out SvgElementNode? mNode) &&
               mNode.Tag.Equals("mask", StringComparison.OrdinalIgnoreCase)
            ? mNode
            : null;
    }

    private static void RenderMaskedNode(
        SvgDocument doc, SvgElementNode node, SvgElementNode maskNode,
        in InheritedStyle parentStyle, ref FrameCanvas canvas,
        Transform2D currentCtm, int depth = 0, HashSet<string>? activeRefs = null)
    {
        if (depth > MaxSvgRecursionDepth) return;
        int w = Math.Clamp((int)MathF.Ceiling(doc.ViewBox.Width), 1, 2048);
        int h = Math.Clamp((int)MathF.Ceiling(doc.ViewBox.Height), 1, 2048);
        float vx = doc.ViewBox.X, vy = doc.ViewBox.Y;
        bool hasCtm = !currentCtm.IsIdentity;
        bool maskUserSpace = maskNode.Attributes.GetValueOrDefault("maskUnits", "").Equals("userSpaceOnUse", StringComparison.OrdinalIgnoreCase);

        byte[] contentPx = new byte[w * h * 4];
        using (GraphicsSurface cSurf = GraphicsSurface.CreateSoftware(w, h))
        {
            FrameCanvas cc = cSurf.BeginFrame();
            try
            {
                cc.Clear(Color.Transparent);
                using FrameCanvas.TransformScope _ = vx != 0f || vy != 0f ? cc.Translate(-vx, -vy) : default;
                using FrameCanvas.TransformScope cScope = hasCtm ? cc.Transform(currentCtm) : default;
                RenderNode(doc, node, in parentStyle, ref cc, currentCtm, depth + 1, activeRefs, skipMask: true);
            }
            finally { cc.Dispose(); }
            cSurf.TryCopyRgba(contentPx);
        }

        byte[] maskPx = new byte[w * h * 4];
        using (GraphicsSurface mSurf = GraphicsSurface.CreateSoftware(w, h))
        {
            FrameCanvas mc = mSurf.BeginFrame();
            try
            {
                mc.Clear(Color.Transparent);
                using FrameCanvas.TransformScope _ = vx != 0f || vy != 0f ? mc.Translate(-vx, -vy) : default;
                using FrameCanvas.TransformScope mScope = (hasCtm && !maskUserSpace) ? mc.Transform(currentCtm) : default;
                var defaultMaskStyle = new InheritedStyle(
                    Fill: "#000000", Stroke: "none", StrokeWidth: 1f, Opacity: 1f, FillOpacity: 1f, StrokeOpacity: 1f,
                    FillRule: PathFillType.Winding, Cap: StrokeCap.Butt, Join: StrokeJoin.Miter, DashArray: null,
                    FontSize: 16f, FontFamily: "Segoe UI");
                Transform2D maskCtm = (hasCtm && !maskUserSpace) ? currentCtm : Transform2D.Identity;
                foreach (SvgElementNode child in maskNode.Children)
                    RenderNode(doc, child, in defaultMaskStyle, ref mc, maskCtm, depth + 1, activeRefs, skipMask: false);
            }
            finally { mc.Dispose(); }
            mSurf.TryCopyRgba(maskPx);
        }

        int n = w * h;
        for (int i = 0; i < n; i++)
        {
            int o = i * 4;
            byte a = contentPx[o + 3];
            if (a == 0) continue;
            int ma = maskPx[o + 3];
            int luma = ((77 * maskPx[o]) + (150 * maskPx[o + 1]) + (29 * maskPx[o + 2])) >> 8;
            int factor = (luma * ma + 127) / 255;
            contentPx[o + 3] = (byte)((a * factor + 127) / 255);
        }

        var composed = new RgbaImage(w, h, contentPx, hasNonOpaqueAlpha: true);
        if (hasCtm && currentCtm.TryInvert(out Transform2D invCtm))
        {
            using FrameCanvas.TransformScope _ = canvas.Transform(invCtm);
            canvas.DrawImage(composed, new RectF(vx, vy, w, h));
        }
        else
        {
            canvas.DrawImage(composed, new RectF(vx, vy, w, h));
        }
    }

    private static VectorPath? ResolveReferencedPath(SvgDocument doc, string? attr)
    {
        if (string.IsNullOrWhiteSpace(attr) || !attr.StartsWith("url(#", StringComparison.OrdinalIgnoreCase) || !attr.EndsWith(')'))
            return null;
        string id = attr[5..^1];
        if (!doc.ElementsById.TryGetValue(id, out SvgElementNode? clipNode)) return null;
        var combined = new VectorPath();
        foreach (SvgElementNode child in clipNode.Children)
        {
            VectorPath? p = BuildShapePath(child, PathFillType.Winding);
            if (p is not null && !p.IsEmpty) combined.AddPath(p);
        }
        return combined.IsEmpty ? null : combined;
    }

    private static bool TryResolveFillColor(in InheritedStyle s, out Color color) =>
        SvgDocument.TryParseSvgColor(s.Fill, out color);

    private static ImageFilter? ResolveImageFilter(SvgDocument doc, string? attr)
    {
        if (string.IsNullOrWhiteSpace(attr) || attr.Equals("none", StringComparison.OrdinalIgnoreCase))
            return null;
        if (attr.StartsWith("url(#", StringComparison.OrdinalIgnoreCase) && attr.EndsWith(')'))
        {
            string id = attr[5..^1];
            if (doc.Filters.TryGetValue(id, out SvgFilterDef? def))
            {
                float sy = def.EffectiveStdDeviationY;
                if (def.IsShadow)
                    return ImageFilter.CreateDropShadow(def.Dx, def.Dy, def.StdDeviation, sy, def.FloodColor);
                if (def.IsOffsetOnly)
                {
                    return def.StdDeviation > 0f || sy > 0f
                        ? ImageFilter.CreateCompose(ImageFilter.CreateOffset(def.Dx, def.Dy), ImageFilter.CreateBlur(def.StdDeviation, sy))
                        : ImageFilter.CreateOffset(def.Dx, def.Dy);
                }
                return ImageFilter.CreateBlur(def.StdDeviation, sy);
            }
        }
        int ds = attr.IndexOf("drop-shadow(", StringComparison.OrdinalIgnoreCase);
        if (ds >= 0)
        {
            int end = attr.IndexOf(')', ds);
            if (end > ds + 12)
            {
                string[] parts = attr[(ds + 12)..end].Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
                float dx = parts.Length > 0 ? SvgDocument.ParseLength(parts[0], 2f) : 2f;
                float dy = parts.Length > 1 ? SvgDocument.ParseLength(parts[1], 2f) : 2f;
                float blur = parts.Length > 2 ? SvgDocument.ParseLength(parts[2], 2f) : 2f;
                Color c = parts.Length > 3 && SvgDocument.TryParseSvgColor(parts[3], out Color pc) ? pc : Color.Rgba(0, 0, 0, 128);
                return ImageFilter.CreateDropShadow(dx, dy, blur, blur, c);
            }
        }
        return null;
    }

    private static InheritedStyle MergeStyle(SvgDocument doc, in InheritedStyle parent, SvgElementNode node)
    {
        string? fv = doc.ResolveAttributeWithCss(node, "fill");
        string? sv = doc.ResolveAttributeWithCss(node, "stroke");
        string? sw = doc.ResolveAttributeWithCss(node, "stroke-width");
        string? op = doc.ResolveAttributeWithCss(node, "opacity");
        string? fo = doc.ResolveAttributeWithCss(node, "fill-opacity");
        string? so = doc.ResolveAttributeWithCss(node, "stroke-opacity");
        string? fr = doc.ResolveAttributeWithCss(node, "fill-rule");
        string? lc = doc.ResolveAttributeWithCss(node, "stroke-linecap");
        string? lj = doc.ResolveAttributeWithCss(node, "stroke-linejoin");
        string? da = doc.ResolveAttributeWithCss(node, "stroke-dasharray");
        string? fs = doc.ResolveAttributeWithCss(node, "font-size");
        string? ff = doc.ResolveAttributeWithCss(node, "font-family");

        return new InheritedStyle(
            Fill: fv ?? parent.Fill,
            Stroke: sv ?? parent.Stroke,
            StrokeWidth: sw is not null ? SvgDocument.ParseLength(sw, parent.StrokeWidth) : parent.StrokeWidth,
            Opacity: op is not null ? Math.Clamp(SvgDocument.ParseFloat(op, 1f), 0f, 1f) : 1f,
            FillOpacity: fo is not null ? Math.Clamp(SvgDocument.ParseFloat(fo, 1f), 0f, 1f) : parent.FillOpacity,
            StrokeOpacity: so is not null ? Math.Clamp(SvgDocument.ParseFloat(so, 1f), 0f, 1f) : parent.StrokeOpacity,
            FillRule: (fr ?? "").ToLowerInvariant() switch { "evenodd" => PathFillType.EvenOdd, "nonzero" => PathFillType.Winding, _ => parent.FillRule },
            Cap: (lc ?? "").ToLowerInvariant() switch { "butt" => StrokeCap.Butt, "round" => StrokeCap.Round, "square" => StrokeCap.Square, _ => parent.Cap },
            Join: (lj ?? "").ToLowerInvariant() switch { "miter" => StrokeJoin.Miter, "round" => StrokeJoin.Round, "bevel" => StrokeJoin.Bevel, _ => parent.Join },
            DashArray: da is not null ? ParseDashArray(da) : parent.DashArray,
            FontSize: fs is not null ? SvgDocument.ParseLength(fs, parent.FontSize) : parent.FontSize,
            FontFamily: ff ?? parent.FontFamily
        );
    }

    private static float[]? ParseDashArray(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Equals("none", StringComparison.OrdinalIgnoreCase)) return null;
        string[] parts = raw.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
        var vals = new List<float>(parts.Length);
        foreach (string p in parts)
        {
            if (float.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) && v > 0f) vals.Add(v);
        }
        if (vals.Count == 0) return null;
        if ((vals.Count & 1) == 1)
        {
            int n = vals.Count;
            for (int i = 0; i < n; i++) vals.Add(vals[i]);
        }
        return [.. vals];
    }

    private static List<PointF> ParsePointList(string raw)
    {
        string[] parts = raw.Split([' ', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var list = new List<PointF>(parts.Length / 2);
        for (int i = 0; i + 1 < parts.Length; i += 2)
        {
            if (float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out float x) &&
                float.TryParse(parts[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y))
                list.Add(new PointF(x, y));
        }
        return list;
    }

    internal static Transform2D? ParseTransformList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        Transform2D result = Transform2D.Identity;
        int pos = 0;
        while (pos < raw.Length)
        {
            int open = raw.IndexOf('(', pos);
            int close = open > 0 ? raw.IndexOf(')', open) : -1;
            if (open < 0 || close < 0) break;
            string fn = raw[pos..open].Trim([' ', ',', '\t', '\r', '\n']).ToLowerInvariant();
            string argsRaw = raw[(open + 1)..close];
            pos = close + 1;
            string[] parts = argsRaw.Split([' ', ',', '\t'], StringSplitOptions.RemoveEmptyEntries);
            float[] a = new float[parts.Length];
            for (int i = 0; i < parts.Length; i++)
                float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out a[i]);

            Transform2D next = fn switch
            {
                "translate" when a.Length >= 1 => Transform2D.CreateTranslation(a[0], a.Length > 1 ? a[1] : 0f),
                "scale" when a.Length >= 1 => Transform2D.CreateScale(a[0], a.Length > 1 ? a[1] : a[0]),
                "rotate" when a.Length >= 1 => Transform2D.CreateRotationDegrees(a[0], a.Length >= 3 ? a[1] : 0f, a.Length >= 3 ? a[2] : 0f),
                "skewx" when a.Length >= 1 => Transform2D.CreateSkew(MathF.Tan(a[0] * MathF.PI / 180f), 0f),
                "skewy" when a.Length >= 1 => Transform2D.CreateSkew(0f, MathF.Tan(a[0] * MathF.PI / 180f)),
                "matrix" when a.Length >= 6 => new Transform2D(a[0], a[1], a[2], a[3], a[4], a[5]),
                _ => Transform2D.Identity
            };
            result = Transform2D.Multiply(in next, in result);
        }
        return result;
    }
}
