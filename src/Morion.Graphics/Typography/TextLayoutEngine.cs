using System.Buffers;
using System.Text;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Typography;

/// <summary>
/// 純託管 TrueType/CFF 向量文字排版與抗鋸齒渲染引擎：支援自動換行、省略號、RTL/BiDi、連字、字距、陰影、向量外框與上下底線。
/// </summary>
public static partial class TextLayoutEngine
{
    private readonly record struct PositionedGlyph(
        RegisteredFontFace Face,
        ushort GlyphId,
        float PenX,
        float MarkDx,
        float MarkDy,
        float Advance,
        bool SynthBold,
        bool SynthItalic,
        float FaceScale = 1f,
        float[]? VarCoords = null,
        int VarWeight = 400);

    [ThreadStatic]
    private static List<(RegisteredFontFace Face, ushort Gid, int Cp, bool SynthBold, bool SynthItalic)>? t_resolvedScratch;

    [ThreadStatic]
    private static List<SubstitutedGlyphEntry>? t_subScratch;

    [ThreadStatic]
    private static List<ShapedGlyph>? t_shapedScratch;

    [ThreadStatic]
    private static List<PositionedGlyph>? t_directGlyphScratch;

    [ThreadStatic]
    private static Stack<List<PositionedGlyph>>? t_glyphListPool;

    private static List<PositionedGlyph> RentGlyphList(int capacity)
    {
        if (t_glyphListPool is { } pool && pool.TryPop(out List<PositionedGlyph>? list))
        {
            if (list.Capacity < capacity) list.Capacity = capacity;
            return list;
        }
        return new List<PositionedGlyph>(capacity);
    }

    private static void ReleaseLines(List<MeasuredLine> lines)
    {
        Stack<List<PositionedGlyph>> pool = t_glyphListPool ??= new Stack<List<PositionedGlyph>>(16);
        for (int i = 0; i < lines.Count; i++)
        {
            List<PositionedGlyph> glyphs = lines[i].Glyphs;
            if (pool.Count >= 32 || ReferenceEquals(glyphs, t_directGlyphScratch)) continue;
            glyphs.Clear();
            pool.Push(glyphs);
        }
    }

    private sealed class MeasuredLine
    {
        public required string Text { get; init; }
        public required List<PositionedGlyph> Glyphs { get; init; }
        public float Width { get; init; }
    }

    public static SizeF MeasureText(
        ReadOnlySpan<char> text,
        in TextStyle style,
        float maxWidth = 0f,
        FontRegistry? registry = null)
    {
        FontRegistry reg = registry ?? FontRegistry.Default;
        float fontSize = Math.Clamp(style.Size > 0f ? style.Size : 14f, 4f, 400f);
        float lineHeight = fontSize * Math.Clamp(style.LineHeight > 0.5f ? style.LineHeight : 1.3f, 0.8f, 3.0f);
        if (text.IsEmpty) return new SizeF(0f, lineHeight);

        if (!reg.HasAnySystemOrRegisteredFont)
        {
            return new SizeF(text.Length * 6f * Math.Max(1f, fontSize / 7.5f), lineHeight);
        }

        if (maxWidth <= 0f && !style.WordWrap && text.IndexOfAny('\n', '\r') < 0)
        {
            if (TryMeasureSingleLineAsciiFast(text, in style, fontSize, reg, out float fastWidth))
            {
                return new SizeF(fastWidth, lineHeight);
            }

            TextShapingFlags shapingFlags = ClassifyShapingNeeds(text, style.Direction);
            if (shapingFlags == TextShapingFlags.LatinLigature)
            {
                return new SizeF(MeasureSingleLineLatinLigatureFallback(text, in style, fontSize, reg), lineHeight);
            }

            if (shapingFlags != TextShapingFlags.None)
            {
                string shaped = ShapeText(text.ToString(), in style, reg, shapingFlags);
                if (TryMeasureSingleLineWidthWithContext(shaped.AsSpan(), in style, fontSize, reg, allowAlreadyReorderedRtl: true, out float shapedFastWidth))
                {
                    return new SizeF(shapedFastWidth, lineHeight);
                }

                List<PositionedGlyph> shapedScratch = t_directGlyphScratch ??= new(64);
                float shapedWidth = MeasureSingleLineInto(shaped.AsSpan(), in style, fontSize, reg, shapedScratch);
                return new SizeF(shapedWidth, lineHeight);
            }

            if (TryMeasureSingleLineWidthWithContext(text, in style, fontSize, reg, allowAlreadyReorderedRtl: false, out fastWidth))
            {
                return new SizeF(fastWidth, lineHeight);
            }

            List<PositionedGlyph> scratch = t_directGlyphScratch ??= new(64);
            float singleWidth = MeasureSingleLineInto(text, in style, fontSize, reg, scratch);
            return new SizeF(singleWidth, lineHeight);
        }

        if (maxWidth > 8f && style.WordWrap && !text.Contains('\n') && !text.Contains('\r') &&
            TryMeasureWrappedAsciiFast(text, in style, fontSize, lineHeight, maxWidth, reg, out SizeF wrappedSize))
        {
            return wrappedSize;
        }

        List<MeasuredLine> lines = LayoutParagraphs(text.ToString(), in style, fontSize, maxWidth, reg);
        float widest = 0f;
        for (int i = 0; i < lines.Count; i++)
        {
            widest = MathF.Max(widest, lines[i].Width);
        }
        int lineCount = lines.Count;
        ReleaseLines(lines);
        return new SizeF(widest, Math.Max(1, lineCount) * lineHeight);
    }

    public static void DrawText(
        byte[] rgbaBuffer,
        int bufferWidth,
        int bufferHeight,
        ReadOnlySpan<char> text,
        RectF bounds,
        in TextStyle style,
        float opacity,
        RectF clip,
        FontRegistry? registry = null)
    {
        if (text.IsEmpty || opacity <= 0.001f || style.Color.A == 0 || bounds.IsEmpty) return;

        FontRegistry reg = registry ?? FontRegistry.Default;
        if (!reg.HasAnySystemOrRegisteredFont)
        {
            SoftwareGraphicsGlyphFont.DrawText(rgbaBuffer, bufferWidth, bufferHeight, text, bounds, style.Color.ScaleAlpha(opacity), style.Size, style.Align, clip);
            return;
        }

        float fontSize = Math.Clamp(style.Size > 0f ? style.Size : 14f, 4f, 400f);
        float lineHeight = fontSize * Math.Clamp(style.LineHeight > 0.5f ? style.LineHeight : 1.3f, 0.8f, 3.0f);

        if (!style.WordWrap && !style.Ellipsis && !text.Contains('\n') &&
            style.Align != TextAlign.Justify && !text.Contains('\r'))
        {
            DrawSingleLineDirect(rgbaBuffer, bufferWidth, bufferHeight, text, bounds, in style, fontSize, lineHeight, opacity, clip, reg);
            return;
        }

        if (style.WordWrap && !style.Ellipsis && style.Align != TextAlign.Justify &&
            bounds.Width > 8f && !text.Contains('\n') && !text.Contains('\r') &&
            TryDrawWrappedAsciiFast(rgbaBuffer, bufferWidth, bufferHeight, text, bounds, in style, fontSize, lineHeight, opacity, clip, reg))
        {
            return;
        }

        float wrapWidth = style.WordWrap || style.Ellipsis ? bounds.Width : 0f;

        List<MeasuredLine> lines = LayoutParagraphs(text.ToString(), in style, fontSize, wrapWidth, reg);
        if (lines.Count == 0) return;

        int maxLines = Math.Max(1, (int)MathF.Floor(MathF.Max(lineHeight, bounds.Height) / lineHeight));
        if (lines.Count > maxLines)
        {
            lines.RemoveRange(maxLines, lines.Count - maxLines);
        }

        if (style.Ellipsis && bounds.Width > 8f)
        {
            for (int i = 0; i < lines.Count; i++)
            {
                if (lines[i].Width > bounds.Width)
                {
                    lines[i] = TruncateWithEllipsis(lines[i].Text, in style, fontSize, bounds.Width, reg);
                }
            }
        }

        float baselineFromLineTop = ComputeCanonicalBaselineFromLineTop(lineHeight);
        bool singleLine = lines.Count == 1 && !style.WordWrap;
        float topOffset = singleLine ? (bounds.Height - lineHeight) * 0.5f : 0f;

        Color mainClr = style.Color.ScaleAlpha(opacity);
        Color shadowClr = style.ShadowColor.ScaleAlpha(opacity);
        Color outlineClr = style.OutlineColor.ScaleAlpha(opacity);

        for (int li = 0; li < lines.Count; li++)
        {
            float lineTop = bounds.Y + topOffset + (li * lineHeight);
            if (lineTop > bounds.Bottom && !singleLine) break;

            MeasuredLine line = lines[li];
            bool isJustifiedLine = style.Align == TextAlign.Justify && style.WordWrap && li < lines.Count - 1 && bounds.Width > line.Width + 1f;
            float startX = style.Align switch
            {
                TextAlign.Center => bounds.X + ((bounds.Width - line.Width) * 0.5f),
                TextAlign.Right => bounds.Right - line.Width,
                _ => bounds.X
            };
            List<PositionedGlyph> renderGlyphs = isJustifiedLine
                ? DistributeJustifySpacing(line, bounds.Width)
                : line.Glyphs;
            float baselineY = lineTop + baselineFromLineTop;

            RenderLineGlyphs(rgbaBuffer, bufferWidth, bufferHeight, renderGlyphs, line.Width, fontSize,
                startX, baselineY, mainClr, shadowClr, outlineClr, in style, clip);
        }

        ReleaseLines(lines);
    }

    private static void DrawSingleLineDirect(
        byte[] rgbaBuffer,
        int bufferWidth,
        int bufferHeight,
        ReadOnlySpan<char> text,
        RectF bounds,
        in TextStyle style,
        float fontSize,
        float lineHeight,
        float opacity,
        RectF clip,
        FontRegistry reg)
    {
        ReadOnlySpan<char> shapedSpan = text;
        string? shapedOwned = null;
        TextShapingFlags shapingFlags = ClassifyShapingNeeds(text, style.Direction);
        if (shapingFlags != TextShapingFlags.None)
        {
            shapedOwned = ShapeText(text.ToString(), in style, reg, shapingFlags);
            shapedSpan = shapedOwned;
        }

        List<PositionedGlyph> glyphs = t_directGlyphScratch ??= new List<PositionedGlyph>(Math.Max(64, shapedSpan.Length));
        float lineWidth = MeasureSingleLineInto(shapedSpan, in style, fontSize, reg, glyphs);

        float baselineFromLineTop = ComputeCanonicalBaselineFromLineTop(lineHeight);
        float topOffset = (bounds.Height - lineHeight) * 0.5f;

        float startX = style.Align switch
        {
            TextAlign.Center => bounds.X + ((bounds.Width - lineWidth) * 0.5f),
            TextAlign.Right => bounds.Right - lineWidth,
            _ => bounds.X
        };
        float baselineY = bounds.Y + topOffset + baselineFromLineTop;

        Color mainClr = style.Color.ScaleAlpha(opacity);
        Color shadowClr = style.ShadowColor.ScaleAlpha(opacity);
        Color outlineClr = style.OutlineColor.ScaleAlpha(opacity);

        RenderLineGlyphs(rgbaBuffer, bufferWidth, bufferHeight, glyphs, lineWidth, fontSize,
            startX, baselineY, mainClr, shadowClr, outlineClr, in style, clip);
        glyphs.Clear();
    }

    private static void RenderLineGlyphs(
        byte[] rgbaBuffer,
        int bufferWidth,
        int bufferHeight,
        List<PositionedGlyph> renderGlyphs,
        float lineWidth,
        float fontSize,
        float startX,
        float baselineY,
        Color mainClr,
        Color shadowClr,
        Color outlineClr,
        in TextStyle style,
        RectF clip)
    {
        if (shadowClr.A > 0)
        {
            DrawGlyphPass(rgbaBuffer, bufferWidth, bufferHeight, renderGlyphs, fontSize,
                startX + style.ShadowOffsetX, baselineY + style.ShadowOffsetY, shadowClr, clip, outlineWidthPx: 0f);
        }

        if (outlineClr.A > 0 && style.OutlineWidth > 0.25f)
        {
            DrawVectorTextOutline(rgbaBuffer, bufferWidth, bufferHeight, renderGlyphs, fontSize,
                startX, baselineY, outlineClr, style.OutlineWidth, clip);
        }

        DrawGlyphPass(rgbaBuffer, bufferWidth, bufferHeight, renderGlyphs, fontSize,
            startX, baselineY, mainClr, clip, outlineWidthPx: 0f);

        if (style.Underline && lineWidth > 0.5f)
        {
            float ruleH = Math.Max(1f, fontSize * 0.075f);
            RectF ul = new(startX, baselineY + Math.Max(1f, fontSize * 0.12f), lineWidth, ruleH);
            SoftwareGraphicsRasterizer.FillRoundRect(rgbaBuffer, bufferWidth, bufferHeight, ul, 0f, mainClr, mainClr, 1f, clip);
        }

        if (style.Strikethrough && lineWidth > 0.5f)
        {
            float ruleH = Math.Max(1f, fontSize * 0.075f);
            RectF st = new(startX, baselineY - (fontSize * 0.30f), lineWidth, ruleH);
            SoftwareGraphicsRasterizer.FillRoundRect(rgbaBuffer, bufferWidth, bufferHeight, st, 0f, mainClr, mainClr, 1f, clip);
        }
    }

    private static MeasuredLine MeasureSingleLine(string text, in TextStyle style, float fontSize, FontRegistry registry)
    {
        List<PositionedGlyph> glyphs = RentGlyphList(text.Length);
        float width = MeasureSingleLineInto(text.AsSpan(), in style, fontSize, registry, glyphs);
        return new MeasuredLine { Text = text, Glyphs = glyphs, Width = width };
    }

    private static float MeasureSingleLineInto(
        ReadOnlySpan<char> text, in TextStyle style, float fontSize, FontRegistry registry, List<PositionedGlyph> glyphs)
    {
        glyphs.Clear();
        if (text.IsEmpty) return 0f;

        List<(RegisteredFontFace Face, ushort Gid, int Cp, bool SynthBold, bool SynthItalic)> resolved = t_resolvedScratch ??= new(64);
        resolved.Clear();

        if (registry.TryResolvePrimaryFont(style.FontFamily, style.Weight, style.Italic, out RegisteredFontFace? primary))
        {
            bool primarySynthBold = style.Weight >= 600 && primary.Weight < 550 &&
                                    !VariableFontMetrics.CanSatisfyWeight(primary.Font, style.Weight);
            bool primarySynthItalic = style.Italic && !primary.Italic;
            foreach (Rune rune in text.EnumerateRunes())
            {
                int cp = rune.Value;
                if (primary.Font.TryGetGlyphId(cp, out ushort gid))
                {
                    resolved.Add((primary, gid, cp, primarySynthBold, primarySynthItalic));
                }
                else if (registry.TryResolveGlyph(style.FontFamily, style.Weight, style.Italic, cp,
                    out RegisteredFontFace? face, out ushort fbGid, out bool synthBold, out bool synthItalic))
                {
                    resolved.Add((face, fbGid, cp, synthBold, synthItalic));
                }
            }
        }
        else
        {
            foreach (Rune rune in text.EnumerateRunes())
            {
                if (registry.TryResolveGlyph(style.FontFamily, style.Weight, style.Italic, rune.Value,
                    out RegisteredFontFace? face, out ushort gid, out bool synthBold, out bool synthItalic))
                {
                    resolved.Add((face, gid, rune.Value, synthBold, synthItalic));
                }
            }
        }

        List<SubstitutedGlyphEntry> subScratch = t_subScratch ??= new(64);
        List<ShapedGlyph> shapedScratch = t_shapedScratch ??= new(64);

        float penX = 0f;
        int idx = 0;
        Span<int> stackCps = stackalloc int[256];
        Span<ushort> stackGids = stackalloc ushort[256];
        while (idx < resolved.Count)
        {
            RegisteredFontFace face = resolved[idx].Face;
            bool sb = resolved[idx].SynthBold;
            bool si = resolved[idx].SynthItalic;
            float[]? varCoords = VariableFontMetrics.ResolveWeightNormalizedCoords(face.Font, style.Weight);
            int varWeight = varCoords is { Length: > 0 } ? Math.Clamp(style.Weight, 100, 950) : 400;
            float faceScale = FontMetricCalibrator.GetFaceScale(style.FontFamily, face, style.Weight);
            float scaledFontSize = fontSize * faceScale;
            float runScale = scaledFontSize / 1000f;
            int runEnd = idx + 1;
            while (runEnd < resolved.Count && ReferenceEquals(resolved[runEnd].Face, face) &&
                   resolved[runEnd].SynthBold == sb && resolved[runEnd].SynthItalic == si)
            {
                runEnd++;
            }

            int count = runEnd - idx;
            int[]? rentedCps = count > 256 ? ArrayPool<int>.Shared.Rent(count) : null;
            ushort[]? rentedGids = count > 256 ? ArrayPool<ushort>.Shared.Rent(count) : null;
            Span<int> runCps = rentedCps is not null ? rentedCps.AsSpan(0, count) : stackCps.Slice(0, count);
            Span<ushort> runGids = rentedGids is not null ? rentedGids.AsSpan(0, count) : stackGids.Slice(0, count);
            try
            {
                bool hasComplex = false;
                for (int k = 0; k < count; k++)
                {
                    int cp = resolved[idx + k].Cp;
                    runCps[k] = cp;
                    runGids[k] = resolved[idx + k].Gid;
                    if (IsComplexScriptCodePoint(cp)) hasComplex = true;
                }

                OpenTypeFeatures effFeatures = style.Features;
                if (hasComplex)
                {
                    effFeatures |= OpenTypeFeatures.ComplexScriptShaping | OpenTypeFeatures.MarkPositioning | OpenTypeFeatures.MarkToMark;
                }
                if (face.Font.FeatureTable.HasContextualGsubLookups || face.Font.FeatureTable.HasAnyGsubSubstitutions ||
                    face.Font.FeatureTable.HasContextualGposLookups || face.Font.FeatureTable.HasAnyMarkOffsets)
                {
                    face.Font.FeatureTable.ShapeGlyphRunInto(runCps, runGids, effFeatures, subScratch, shapedScratch,
                        advanceWidthsDesignUnits: face.Font.AdvanceWidths);
                    bool gposAppliedKern = (effFeatures & OpenTypeFeatures.PairKerning) == OpenTypeFeatures.PairKerning && face.Font.FeatureTable.HasGposKernLookups;
                    int runGlyphBase = glyphs.Count;
                    int lastBaseGlyphIdx = -1;
                    ushort prevGid = 0;

                    for (int k = 0; k < shapedScratch.Count; k++)
                    {
                        ShapedGlyph sg = shapedScratch[k];
                        bool isMark = IsCombiningMark(sg.SourceCodePoint) ||
                                      face.Font.FeatureTable.Gdef.GetGlyphClass(sg.GlyphId) == GdefGlyphClass.Mark;
                        float gposDx = face.Font.ScaleTo1000(sg.XPlacement) * runScale;
                        float gposDy = -face.Font.ScaleTo1000(sg.YPlacement) * runScale;
                        bool usedLegacyMark = false;
                        if (isMark && gposDx == 0f && gposDy == 0f && sg.AttachOffset == 0 && lastBaseGlyphIdx >= 0 &&
                            face.Font.FeatureTable.TryGetMarkOffset(prevGid, sg.GlyphId, out short dxDu, out short dyDu))
                        {
                            gposDx = face.Font.ScaleTo1000(dxDu) * runScale;
                            gposDy = -face.Font.ScaleTo1000(dyDu) * runScale;
                            usedLegacyMark = true;
                        }
                        if (!isMark && k > 0 && !gposAppliedKern)
                            penX += face.Font.GetKerningAdjustment1000(prevGid, sg.GlyphId) * runScale;

                        float advBase = face.Font.GetAdvanceWidth1000(sg.GlyphId, varCoords);
                        float advDelta = face.Font.ScaleTo1000(sg.XAdvance);
                        float adv = isMark
                            ? Math.Max(0f, advDelta * runScale)
                            : Math.Max(0f, ((advBase + advDelta) * runScale) + style.LetterSpacing);
                        if (sb && !isMark) adv += Math.Max(0.4f, scaledFontSize * 0.03f);

                        float drawX;
                        float drawY;
                        if (sg.AttachOffset < 0 && (uint)(runGlyphBase + k + sg.AttachOffset) < (uint)glyphs.Count)
                        {
                            PositionedGlyph parent = glyphs[runGlyphBase + k + sg.AttachOffset];
                            drawX = parent.PenX + gposDx;
                            drawY = parent.MarkDy + gposDy;
                        }
                        else if (usedLegacyMark && lastBaseGlyphIdx >= 0)
                        {
                            PositionedGlyph parent = glyphs[lastBaseGlyphIdx];
                            drawX = parent.PenX + gposDx;
                            drawY = parent.MarkDy + gposDy;
                        }
                        else if (isMark && gposDx == 0f && adv == 0f)
                        {
                            drawX = Math.Max(0f, penX - (scaledFontSize * 0.35f));
                            drawY = gposDy;
                        }
                        else
                        {
                            drawX = penX + gposDx;
                            drawY = gposDy;
                        }

                        if (!isMark)
                        {
                            lastBaseGlyphIdx = glyphs.Count;
                            prevGid = sg.GlyphId;
                        }
                        glyphs.Add(new PositionedGlyph(face, sg.GlyphId, drawX, 0f, drawY, adv, sb, si, faceScale, varCoords, varWeight));
                        penX += adv;
                    }
                }
                else
                {
                    ushort prevGid = 0;
                    for (int k = 0; k < count; k++)
                    {
                        ushort gid = style.Features != OpenTypeFeatures.None
                            ? face.Font.FeatureTable.ApplyFeatureChain(runGids[k], style.Features)
                            : runGids[k];
                        bool isMark = IsCombiningMark(runCps[k]);
                        if (!isMark && k > 0) penX += face.Font.GetKerningAdjustment1000(prevGid, gid) * runScale;
                        float adv = isMark ? 0f : (face.Font.GetAdvanceWidth1000(gid, varCoords) * runScale) + style.LetterSpacing;
                        if (sb && !isMark) adv += Math.Max(0.4f, scaledFontSize * 0.03f);
                        float drawX = isMark ? Math.Max(0f, penX - (scaledFontSize * 0.35f)) : penX;
                        glyphs.Add(new PositionedGlyph(face, gid, drawX, 0f, 0f, adv, sb, si, faceScale, varCoords, varWeight));
                        penX += adv;
                        if (!isMark) prevGid = gid;
                    }
                }
            }
            finally
            {
                if (rentedCps is not null) ArrayPool<int>.Shared.Return(rentedCps);
                if (rentedGids is not null) ArrayPool<ushort>.Shared.Return(rentedGids);
            }
            idx = runEnd;
        }

        return Math.Max(0f, penX - (glyphs.Count > 0 ? style.LetterSpacing : 0f));
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal static bool IsComplexScriptCodePoint(int cp) =>
        (uint)(cp - 0x0300) <= (0x036F - 0x0300) ||
        (uint)(cp - 0x0590) <= (0x17FF - 0x0590) ||
        (uint)(cp - 0x1AB0) <= (0x1AFF - 0x1AB0) ||
        (uint)(cp - 0x1DC0) <= (0x1DFF - 0x1DC0) ||
        (uint)(cp - 0x20D0) <= (0x20FF - 0x20D0) ||
        (uint)(cp - 0xFE20) <= (0xFE2F - 0xFE20);

    private static float ComputeCanonicalBaselineFromLineTop(float lineHeight)
        => MathF.Round(MathF.Max(1f, lineHeight) * 0.78f);

    private static void DrawGlyphPass(
        byte[] rgbaBuffer,
        int bufW,
        int bufH,
        List<PositionedGlyph> glyphs,
        float fontSize,
        float originX,
        float baselineY,
        Color color,
        RectF clip,
        float outlineWidthPx,
        FontEdging edging = FontEdging.Antialias)
    {
        if (color.A == 0) return;

        for (int i = 0; i < glyphs.Count; i++)
        {
            PositionedGlyph pg = glyphs[i];
            float glyphFontSize = fontSize * pg.FaceScale;
            float pxOrigin = originX + pg.PenX + pg.MarkDx;
            float pyOrigin = baselineY + pg.MarkDy;

            if (outlineWidthPx <= 0f && pg.Face.Font.HasColorTables && ColorFontRenderer.TryDrawColorGlyph(
                    rgbaBuffer, bufW, bufH, pg.Face.Font, pg.GlyphId, glyphFontSize, pxOrigin, pyOrigin, color, clip))
            {
                continue;
            }

            RasterizedGlyph mask = TrueTypeGlyphRasterizer.GetOrRasterize(
                pg.Face.FontId, pg.Face.Font, pg.GlyphId, glyphFontSize, pg.SynthBold, pg.SynthItalic,
                edging, pxOrigin - MathF.Floor(pxOrigin), GlyphClarityAndGamma.ShouldAutoHint(glyphFontSize), pg.VarCoords, pg.VarWeight);
            if (mask.IsEmpty) continue;

            int gx = (int)MathF.Floor(pxOrigin) + mask.BearingX;
            int gy = (int)MathF.Round(pyOrigin) + mask.BearingY;
            BlitGlyphMask(rgbaBuffer, bufW, bufH, mask, gx, gy, color, clip);
        }
    }

    internal static void BlitGlyphMask(
        byte[] rgbaBuffer,
        int bufW,
        int bufH,
        RasterizedGlyph mask,
        int gx,
        int gy,
        Color color,
        RectF clip)
    {
        int x0 = Math.Max(0, Math.Max((int)MathF.Floor(clip.X), gx));
        int y0 = Math.Max(0, Math.Max((int)MathF.Floor(clip.Y), gy));
        int x1 = Math.Min(bufW, Math.Min((int)MathF.Ceiling(clip.Right), gx + mask.Width));
        int y1 = Math.Min(bufH, Math.Min((int)MathF.Ceiling(clip.Bottom), gy + mask.Height));

        if (mask.IsSubpixel && mask.SubpixelRgbMask is { Length: > 0 } rgbMask)
        {
            ref byte gammaLut = ref GlyphClarityAndGamma.GetCoverageLutRef(color.R, color.G, color.B);
            float aScale = color.A / 255f;
            for (int py = y0; py < y1; py++)
            {
                int maskRow = (py - gy) * mask.Width * 3;
                int dstRow = py * bufW * 4;
                for (int px = x0; px < x1; px++)
                {
                    int mOff = maskRow + ((px - gx) * 3);
                    byte rawR = rgbMask[mOff], rawG = rgbMask[mOff + 1], rawB = rgbMask[mOff + 2];
                    if ((rawR | rawG | rawB) == 0) continue;
                    byte covR = System.Runtime.CompilerServices.Unsafe.Add(ref gammaLut, rawR);
                    byte covG = System.Runtime.CompilerServices.Unsafe.Add(ref gammaLut, rawG);
                    byte covB = System.Runtime.CompilerServices.Unsafe.Add(ref gammaLut, rawB);
                    int dOff = dstRow + (px * 4);
                    byte dstA = rgbaBuffer[dOff + 3];
                    float aR = (covR / 255f) * aScale;
                    float aG = (covG / 255f) * aScale;
                    float aB = (covB / 255f) * aScale;
                    if (dstA == 255)
                    {
                        rgbaBuffer[dOff] = (byte)Math.Clamp(MathF.Round(rgbaBuffer[dOff] + (color.R - rgbaBuffer[dOff]) * aR), 0, 255);
                        rgbaBuffer[dOff + 1] = (byte)Math.Clamp(MathF.Round(rgbaBuffer[dOff + 1] + (color.G - rgbaBuffer[dOff + 1]) * aG), 0, 255);
                        rgbaBuffer[dOff + 2] = (byte)Math.Clamp(MathF.Round(rgbaBuffer[dOff + 2] + (color.B - rgbaBuffer[dOff + 2]) * aB), 0, 255);
                    }
                    else if (dstA == 0)
                    {
                        byte outA = (byte)Math.Clamp(Math.Max(covR, Math.Max(covG, covB)) * color.A / 255, 0, 255);
                        rgbaBuffer[dOff] = color.R;
                        rgbaBuffer[dOff + 1] = color.G;
                        rgbaBuffer[dOff + 2] = color.B;
                        rgbaBuffer[dOff + 3] = outA;
                    }
                    else
                    {
                        float da = dstA / 255f;
                        float sa = MathF.Max(aR, MathF.Max(aG, aB));
                        float outA = sa + (da * (1f - sa));
                        if (outA > 1e-5f)
                        {
                            rgbaBuffer[dOff] = (byte)Math.Clamp(MathF.Round(((color.R * aR) + (rgbaBuffer[dOff] * da * (1f - aR))) / outA), 0, 255);
                            rgbaBuffer[dOff + 1] = (byte)Math.Clamp(MathF.Round(((color.G * aG) + (rgbaBuffer[dOff + 1] * da * (1f - aG))) / outA), 0, 255);
                            rgbaBuffer[dOff + 2] = (byte)Math.Clamp(MathF.Round(((color.B * aB) + (rgbaBuffer[dOff + 2] * da * (1f - aB))) / outA), 0, 255);
                            rgbaBuffer[dOff + 3] = (byte)Math.Clamp(MathF.Round(outA * 255f), 0, 255);
                        }
                    }
                }
            }
            return;
        }

        BlitGlyphMaskClipped(rgbaBuffer, bufW, mask, gx, gy, color, x0, y0, x1, y1);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static void BlendGlyphMaskPixel(byte[] rgbaBuffer, int di, int colorR, int colorG, int colorB, int sa)
    {
        if (sa == 255)
        {
            rgbaBuffer[di] = (byte)colorR;
            rgbaBuffer[di + 1] = (byte)colorG;
            rgbaBuffer[di + 2] = (byte)colorB;
            rgbaBuffer[di + 3] = 255;
        }
        else if (rgbaBuffer[di + 3] == 255)
        {
            int inv = 255 - sa;
            int r = (colorR * sa) + (rgbaBuffer[di] * inv) + 128;
            int g = (colorG * sa) + (rgbaBuffer[di + 1] * inv) + 128;
            int b = (colorB * sa) + (rgbaBuffer[di + 2] * inv) + 128;
            rgbaBuffer[di] = (byte)((r + (r >> 8)) >> 8);
            rgbaBuffer[di + 1] = (byte)((g + (g >> 8)) >> 8);
            rgbaBuffer[di + 2] = (byte)((b + (b >> 8)) >> 8);
        }
        else
        {
            SoftwareGraphicsRasterizer.BlendPixel(rgbaBuffer, di, new Color((byte)colorR, (byte)colorG, (byte)colorB, (byte)sa));
        }
    }

    private static bool IsCombiningMark(int codePoint) =>
        codePoint >= 0x0300 &&
        System.Globalization.CharUnicodeInfo.GetUnicodeCategory(codePoint) == System.Globalization.UnicodeCategory.NonSpacingMark;

    public static VectorPath GetTextPath(
        ReadOnlySpan<char> text,
        in TextStyle style,
        RectF bounds = default,
        FontRegistry? registry = null)
    {
        var path = new VectorPath { FillType = PathFillType.Winding };
        if (text.IsEmpty) return path;

        FontRegistry reg = registry ?? FontRegistry.Default;
        if (!reg.HasAnySystemOrRegisteredFont) return path;

        float fontSize = Math.Clamp(style.Size > 0f ? style.Size : 14f, 4f, 400f);
        float lineHeight = fontSize * Math.Clamp(style.LineHeight > 0.5f ? style.LineHeight : 1.3f, 0.8f, 3.0f);
        float wrapWidth = (style.WordWrap || style.Ellipsis) && bounds.Width > 0f ? bounds.Width : 0f;

        List<MeasuredLine> lines = LayoutParagraphs(text.ToString(), in style, fontSize, wrapWidth, reg);
        if (lines.Count == 0) return path;

        float baselineFromLineTop = ComputeCanonicalBaselineFromLineTop(lineHeight);
        bool singleLine = lines.Count == 1 && !style.WordWrap;
        float topOffset = singleLine ? (bounds.Height - lineHeight) * 0.5f : 0f;

        for (int li = 0; li < lines.Count; li++)
        {
            float lineTop = bounds.Y + topOffset + (li * lineHeight);
            MeasuredLine line = lines[li];
            float startX = style.Align switch
            {
                TextAlign.Center => bounds.X + ((bounds.Width - line.Width) * 0.5f),
                TextAlign.Right => bounds.Right - line.Width,
                _ => bounds.X
            };
            float baselineY = lineTop + baselineFromLineTop;

            for (int gi = 0; gi < line.Glyphs.Count; gi++)
            {
                PositionedGlyph pg = line.Glyphs[gi];
                VectorPath glyphPath = TrueTypeGlyphOutlineDecoder.DecodeToVectorPath(
                    pg.Face.Font, pg.GlyphId, fontSize * pg.FaceScale,
                    startX + pg.PenX + pg.MarkDx, baselineY + pg.MarkDy, pg.SynthItalic, pg.VarCoords);
                if (!glyphPath.IsEmpty) path.AddPath(glyphPath);
            }
        }
        return path;
    }
}
