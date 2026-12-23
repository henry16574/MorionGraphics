using System.Text;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Typography;

public static partial class TextLayoutEngine
{
    private static void DrawVectorTextOutline(
        byte[] rgbaBuffer,
        int bufW,
        int bufH,
        List<PositionedGlyph> glyphs,
        float fontSize,
        float originX,
        float baselineY,
        Color outlineColor,
        float outlineWidth,
        RectF clip)
    {
        var outlinePaint = new Paint
        {
            Color = outlineColor,
            IsStroke = true,
            StrokeWidth = outlineWidth * 2f,
            StrokeCap = StrokeCap.Round,
            StrokeJoin = StrokeJoin.Round,
            Antialias = true
        };

        var combined = new VectorPath { FillType = PathFillType.Winding };
        for (int i = 0; i < glyphs.Count; i++)
        {
            PositionedGlyph pg = glyphs[i];
            VectorPath gp = TrueTypeGlyphOutlineDecoder.DecodeToVectorPath(
                pg.Face.Font, pg.GlyphId, fontSize * pg.FaceScale, originX + pg.PenX + pg.MarkDx, baselineY + pg.MarkDy, pg.SynthItalic, pg.VarCoords);
            if (!gp.IsEmpty) combined.AddPath(gp);
        }

        if (!combined.IsEmpty)
        {
            VectorPath stroked = PathStroker.StrokeToFillPath(combined, outlinePaint.ToStroke());
            var fillPaint = new Paint { Color = outlineColor, Antialias = true };
            VectorPathRasterizer.RasterizePath(rgbaBuffer, bufW, bufH, stroked, fillPaint, Transform2D.Identity, 1f, clip);
        }
    }

    private static List<PositionedGlyph> DistributeJustifySpacing(MeasuredLine line, float targetWidth)
    {
        if (line.Glyphs.Count <= 1 || line.Width >= targetWidth) return line.Glyphs;
        int spaceGaps = 0;
        for (int i = 0; i < line.Text.Length && i < line.Glyphs.Count; i++)
        {
            if (line.Text[i] == ' ') spaceGaps++;
        }

        float extra = targetWidth - line.Width;
        int gaps = spaceGaps > 0 ? spaceGaps : Math.Max(1, line.Glyphs.Count - 1);
        float deltaPerGap = extra / gaps;

        var adjusted = new List<PositionedGlyph>(line.Glyphs.Count);
        float accum = 0f;
        for (int i = 0; i < line.Glyphs.Count; i++)
        {
            PositionedGlyph pg = line.Glyphs[i];
            adjusted.Add(pg with { PenX = pg.PenX + accum });
            bool isGap = spaceGaps > 0 ? (i < line.Text.Length && line.Text[i] == ' ') : (i + 1 < line.Glyphs.Count);
            if (isGap) accum += deltaPerGap;
        }
        return adjusted;
    }

    public static VectorPath BuildTextOnPathVectorPath(
        ReadOnlySpan<char> text,
        VectorPath path,
        in TextStyle style,
        float hOffset = 0f,
        float vOffset = 0f,
        FontRegistry? registry = null)
    {
        var result = new VectorPath { FillType = PathFillType.Winding };
        ArgumentNullException.ThrowIfNull(path);
        if (text.IsEmpty || path.IsEmpty) return result;

        FontRegistry reg = registry ?? FontRegistry.Default;
        if (!reg.HasAnySystemOrRegisteredFont) return result;

        float fontSize = Math.Clamp(style.Size > 0f ? style.Size : 14f, 4f, 400f);
        string shaped = ShapeText(text.ToString(), in style, reg);
        MeasuredLine line = MeasureSingleLine(shaped, in style, fontSize, reg);
        if (line.Glyphs.Count == 0) return result;

        var measure = new PathMeasure(path);
        float pathLen = measure.Length;
        if (pathLen <= 1e-3f) return result;

        for (int i = 0; i < line.Glyphs.Count; i++)
        {
            PositionedGlyph pg = line.Glyphs[i];
            float glyphFontSize = fontSize * pg.FaceScale;
            float dist = hOffset + pg.PenX + (pg.Advance * 0.5f);
            if (dist < 0f || dist > pathLen) continue;
            if (!measure.GetPositionAndTangent(dist, out PointF pos, out PointF tan)) continue;

            float angleRad = MathF.Atan2(tan.Y, tan.X);
            float normalX = -tan.Y;
            float normalY = tan.X;

            VectorPath gp = TrueTypeGlyphOutlineDecoder.DecodeToVectorPath(
                pg.Face.Font, pg.GlyphId, glyphFontSize, -(pg.Advance * 0.5f), 0f, pg.SynthItalic, pg.VarCoords);
            if (gp.IsEmpty) continue;

            Transform2D rot = Transform2D.CreateRotationDegrees(angleRad * (180f / MathF.PI));
            Transform2D tr = Transform2D.CreateTranslation(pos.X + (normalX * vOffset), pos.Y + (normalY * vOffset));
            Transform2D xform = Transform2D.Multiply(in rot, in tr);
            gp.Transform(in xform);
            result.AddPath(gp);
        }
        return result;
    }

    public static void DrawTextOnPath(
        byte[] rgbaBuffer,
        int bufW,
        int bufH,
        ReadOnlySpan<char> text,
        VectorPath path,
        in TextStyle style,
        float hOffset = 0f,
        float vOffset = 0f,
        float opacity = 1f,
        RectF clip = default,
        FontRegistry? registry = null)
    {
        if (opacity <= 0.001f || style.Color.A == 0) return;
        RectF effClip = clip.IsEmpty ? new RectF(0f, 0f, bufW, bufH) : clip;
        VectorPath combined = BuildTextOnPathVectorPath(text, path, in style, hOffset, vOffset, registry);
        if (combined.IsEmpty) return;

        if (style.OutlineColor.A > 0 && style.OutlineWidth > 0.25f)
        {
            var outlineStroke = new Stroke(style.OutlineColor, style.OutlineWidth * 2f, StrokeCap.Round, StrokeJoin.Round);
            VectorPath stroked = PathStroker.StrokeToFillPath(combined, in outlineStroke);
            VectorPathRasterizer.RasterizePath(rgbaBuffer, bufW, bufH, stroked, new Paint { Color = style.OutlineColor, Antialias = true }, Transform2D.Identity, opacity, effClip);
        }
        VectorPathRasterizer.RasterizePath(rgbaBuffer, bufW, bufH, combined, new Paint { Color = style.Color, Antialias = true }, Transform2D.Identity, opacity, effClip);
    }
}
