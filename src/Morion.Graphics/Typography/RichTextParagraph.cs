using System.Buffers.Binary;
using System.Text;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Typography;

/// <summary>標準字型度量指標（對應 Skia <c>SKFontMetrics</c>）。</summary>
public readonly record struct FontMetrics(
    float Ascent,
    float Descent,
    float Leading,
    float CapHeight,
    float XHeight,
    float UnderlinePosition,
    float UnderlineThickness,
    float StrikeoutPosition,
    float StrikeoutThickness)
{
    public static FontMetrics FromFont(ParsedFont font, float sizePx)
    {
        ArgumentNullException.ThrowIfNull(font);
        float scale = sizePx / MathF.Max(1f, font.UnitsPerEm);
        float asc = -MathF.Abs(font.Ascender * scale);
        float desc = MathF.Abs(font.Descender * scale);
        float lead = MathF.Max(0f, font.LineGap * scale);
        float cap = font.CapHeight > 0 ? font.CapHeight * scale : MathF.Abs(asc) * 0.72f;
        float xh = MathF.Abs(asc) * 0.52f;
        if (font.TryGetTableSpan("OS/2", out ReadOnlySpan<byte> os2) && os2.Length >= 90)
        {
            short sx = BinaryPrimitives.ReadInt16BigEndian(os2.Slice(86, 2));
            if (sx > 0) xh = sx * scale;
        }
        float ulThk = MathF.Max(1f, sizePx * 0.06f);
        return new FontMetrics(asc, desc, lead, cap, xh, sizePx * 0.12f, ulThk, -cap * 0.38f, ulThk);
    }
}

public sealed record TextSpan(
    string Text,
    TextStyle Style,
    Paint? Paint = null,
    FontVariationAxis[]? VariationAxes = null);

/// <summary>多樣式富文本段落排版引擎（支援 UAX #14 CJK 避頭尾斷行、BiDi 視覺重排、Justify、文字裝飾、點擊測試與選取矩形）。</summary>
public sealed class RichTextParagraph
{
    private readonly record struct ShapedChar(
        int SpanIndex,
        int LogicalIndex,
        int Length,
        RegisteredFontFace Face,
        ushort GlyphId,
        float Size,
        float Advance,
        bool SynthBold,
        bool SynthItalic,
        Color Color,
        Paint? CustomPaint,
        float[]? VarCoords,
        int VarWeight,
        bool IsSpace,
        bool IsLineBreak,
        int RuneValue,
        float LineHeightFactor,
        bool Underline,
        bool Strikethrough,
        Color ShadowColor,
        float ShadowOffsetX,
        float ShadowOffsetY,
        Color OutlineColor,
        float OutlineWidth);

    private sealed class LaidOutLine
    {
        public required List<(ShapedChar Glyph, float PenX)> Glyphs { get; init; }
        public float BaselineY { get; init; }
        public float TopY { get; init; }
        public float Height { get; init; }
        public float Width { get; init; }
        public int StartChar { get; init; }
        public int EndChar { get; init; }
    }

    private readonly List<TextSpan> _spans = [];
    private readonly List<LaidOutLine> _lines = [];
    private float _maxWidth;
    private int _totalChars;

    public IReadOnlyList<TextSpan> Spans => _spans;
    public TextAlign Align { get; set; } = TextAlign.Left;
    public TextDirection Direction { get; set; } = TextDirection.Auto;
    public int MaxLines { get; set; } = int.MaxValue;
    public float TotalHeight { get; private set; }
    public float MaxIntrinsicWidth { get; private set; }
    public int LineCount => _lines.Count;

    public RichTextParagraph AddSpan(TextSpan span)
    {
        ArgumentNullException.ThrowIfNull(span);
        _spans.Add(span);
        return this;
    }

    public void Layout(float maxWidth, FontRegistry? registry = null)
    {
        _lines.Clear();
        _maxWidth = maxWidth > 1f ? maxWidth : float.MaxValue;
        FontRegistry reg = registry ?? FontRegistry.Default;
        var chars = new List<ShapedChar>();
        _totalChars = 0;

        TextDirection paraDir = Direction;
        if (paraDir == TextDirection.Auto)
        {
            var allText = new StringBuilder();
            for (int si = 0; si < _spans.Count; si++)
            {
                if (!string.IsNullOrEmpty(_spans[si].Text))
                    allText.Append(_spans[si].Text);
            }
            paraDir = BiDiShapingEngine.ResolveBaseDirection(allText.ToString(), TextDirection.Auto);
        }

        for (int si = 0; si < _spans.Count; si++)
        {
            TextSpan sp = _spans[si];
            if (string.IsNullOrEmpty(sp.Text)) continue;
            float sz = Math.Clamp(sp.Style.Size > 0f ? sp.Style.Size : 14f, 4f, 400f);
            float lhFactor = Math.Clamp(sp.Style.LineHeight > 0.5f ? sp.Style.LineHeight : 1.3f, 0.8f, 3.0f);
            string txt = sp.Text;
            RegisteredFontFace? prevFace = null;
            ushort prevGid = 0;

            for (int i = 0; i < txt.Length;)
            {
                if (txt[i] == '\r') { _totalChars++; i++; continue; }
                if (txt[i] == '\n')
                {
                    chars.Add(new ShapedChar(
                        si, _totalChars, 1, null!, 0, sz, 0f, false, false,
                        sp.Style.Color, sp.Paint, null, 400, false, true, '\n', lhFactor,
                        false, false, default, 0f, 0f, default, 0f));
                    prevFace = null;
                    prevGid = 0;
                    _totalChars++;
                    i++;
                    continue;
                }

                Rune r = TextLayoutEngine.ReadRuneAtSafe(txt, i, out int rLen);
                int rVal = r.Value;
                if (reg.TryResolveGlyph(sp.Style.FontFamily, sp.Style.Weight, sp.Style.Italic, rVal,
                        out RegisteredFontFace? face, out ushort gid, out bool sBold, out bool sItalic))
                {
                    float[]? varCoords = sp.VariationAxes is { Length: > 0 }
                        ? VariableFontSupport.NormalizeCoordinates(face.Font, sp.VariationAxes)
                        : VariableFontMetrics.ResolveWeightNormalizedCoords(face.Font, sp.Style.Weight);
                    int varWeight = varCoords is { Length: > 0 }
                        ? (sp.VariationAxes is { Length: > 0 }
                            ? VariableFontMetrics.EstimateWeightFromNormalizedCoords(face.Font, varCoords)
                            : Math.Clamp(sp.Style.Weight, 100, 950))
                        : 400;

                    float scale = sz / 1000f;
                    float synthBoldAdd = sBold ? MathF.Max(0.4f, sz * 0.03f) : 0f;
                    float kern = prevFace is not null && ReferenceEquals(prevFace, face)
                        ? face.Font.GetKerningAdjustment1000(prevGid, gid) * scale
                        : 0f;
                    float adv = (face.Font.GetAdvanceWidth1000(gid, varCoords) * scale) +
                                sp.Style.LetterSpacing + synthBoldAdd + kern;
                    if (adv < 0f && rVal != ' ') adv = 0f;

                    chars.Add(new ShapedChar(
                        si, _totalChars, rLen, face, gid, sz, adv, sBold, sItalic,
                        sp.Style.Color, sp.Paint, varCoords, varWeight, rVal == ' ', false, rVal, lhFactor,
                        sp.Style.Underline, sp.Style.Strikethrough,
                        sp.Style.ShadowColor, sp.Style.ShadowOffsetX, sp.Style.ShadowOffsetY,
                        sp.Style.OutlineColor, sp.Style.OutlineWidth));
                    prevFace = face;
                    prevGid = gid;
                }
                _totalChars += rLen;
                i += rLen;
            }
        }

        float curY = 0f;
        int idx = 0;
        float widest = 0f;
        while (idx < chars.Count && _lines.Count < MaxLines)
        {
            if (chars[idx].IsLineBreak)
            {
                float emptyH = chars[idx].Size * chars[idx].LineHeightFactor;
                _lines.Add(new LaidOutLine { Glyphs = [], BaselineY = curY + chars[idx].Size * 0.85f, TopY = curY, Height = emptyH, Width = 0f, StartChar = chars[idx].LogicalIndex, EndChar = chars[idx].LogicalIndex });
                curY += emptyH;
                idx++;
                continue;
            }

            float w = 0f;
            int lastBreak = -1;
            int lineEnd = idx;
            while (lineEnd < chars.Count && !chars[lineEnd].IsLineBreak)
            {
                ShapedChar sc = chars[lineEnd];
                if (w > 0f && w + sc.Advance > _maxWidth) break;
                w += sc.Advance;
                if (CanBreakAfter(chars, lineEnd)) lastBreak = lineEnd + 1;
                lineEnd++;
            }

            bool wrapped = lineEnd < chars.Count && !chars[lineEnd].IsLineBreak;
            if (wrapped && lastBreak > idx && lineEnd - idx > 1)
                lineEnd = lastBreak;
            if (lineEnd == idx) lineEnd = idx + 1;

            int lineCount = lineEnd - idx;
            var lineChars = new List<ShapedChar>(lineCount);
            float maxSz = 14f, maxLineH = 0f, lineAdv = 0f;
            for (int k = idx; k < lineEnd; k++)
            {
                ShapedChar sc = chars[k];
                lineChars.Add(sc);
                maxSz = MathF.Max(maxSz, sc.Size);
                maxLineH = MathF.Max(maxLineH, sc.Size * sc.LineHeightFactor);
                lineAdv += sc.Advance;
            }

            // Reorder line visually via UAX #9 BiDi levels when RTL or BiDi controls are present
            var runeList = new List<int>(lineCount);
            for (int k = 0; k < lineCount; k++) runeList.Add(lineChars[k].RuneValue);
            if (paraDir == TextDirection.RightToLeft || BiDiShapingEngine.ContainsRtlOrBidiControls(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(runeList)))
            {
                List<(int SourceIndex, bool Mirror)> visualOrder = BiDiShapingEngine.ComputeVisualRuneOrder(runeList, paraDir);
                var reordered = new List<ShapedChar>(visualOrder.Count);
                for (int k = 0; k < visualOrder.Count; k++)
                {
                    (int srcIdx, bool mirror) = visualOrder[k];
                    ShapedChar sc = lineChars[srcIdx];
                    if (mirror && sc.Face is not null &&
                        BiDiShapingEngine.TryMirrorBracket(sc.RuneValue, out int mirroredCp) &&
                        sc.Face.Font.TryGetGlyphId(mirroredCp, out ushort mirroredGid))
                    {
                        sc = sc with { GlyphId = mirroredGid, RuneValue = mirroredCp };
                    }
                    reordered.Add(sc);
                }
                lineChars = reordered;
            }

            float lineH = MathF.Max(maxSz * 0.8f, maxLineH);
            float asc = maxSz * 0.85f;
            if (chars[idx].Face is { Font: var firstFont }) asc = (firstFont.Ascent1000 / 1000f) * maxSz;

            bool justify = Align == TextAlign.Justify && wrapped && _maxWidth < float.MaxValue * 0.5f;
            var placed = new List<(ShapedChar Glyph, float PenX)>(lineChars.Count);
            float extraSpace = justify ? MathF.Max(0f, _maxWidth - lineAdv) : 0f;
            int gaps = 0;
            if (justify)
            {
                for (int k = 0; k < lineChars.Count - 1; k++) if (lineChars[k].IsSpace) gaps++;
                if (gaps == 0) gaps = Math.Max(1, lineChars.Count - 1);
            }
            float gapDelta = justify && gaps > 0 ? extraSpace / gaps : 0f;
            float startX = Align switch
            {
                TextAlign.Center when _maxWidth < float.MaxValue * 0.5f => (_maxWidth - lineAdv) * 0.5f,
                TextAlign.Right when _maxWidth < float.MaxValue * 0.5f => _maxWidth - lineAdv,
                _ => 0f
            };
            float pen = startX;
            for (int k = 0; k < lineChars.Count; k++)
            {
                placed.Add((lineChars[k], pen));
                pen += lineChars[k].Advance;
                if (justify && k < lineChars.Count - 1 && (lineChars[k].IsSpace || gaps == lineChars.Count - 1)) pen += gapDelta;
            }
            widest = MathF.Max(widest, justify ? _maxWidth : lineAdv);
            _lines.Add(new LaidOutLine
            {
                Glyphs = placed,
                BaselineY = curY + asc,
                TopY = curY,
                Height = lineH,
                Width = lineAdv,
                StartChar = chars[idx].LogicalIndex,
                EndChar = chars[lineEnd - 1].LogicalIndex + chars[lineEnd - 1].Length
            });
            curY += lineH;
            idx = lineEnd;
            if (idx < chars.Count && chars[idx].IsLineBreak) idx++;
        }

        TotalHeight = curY;
        MaxIntrinsicWidth = widest;
    }

    public int HitTest(PointF point)
    {
        if (_lines.Count == 0) return 0;
        LaidOutLine line = _lines[^1];
        for (int i = 0; i < _lines.Count; i++)
        {
            if (point.Y <= _lines[i].TopY + _lines[i].Height || i == _lines.Count - 1)
            {
                line = _lines[i];
                break;
            }
        }
        foreach ((ShapedChar g, float penX) in line.Glyphs)
        {
            if (point.X <= penX + (g.Advance * 0.5f)) return g.LogicalIndex;
        }
        return line.EndChar;
    }

    public IReadOnlyList<RectF> GetSelectionRects(int startChar, int endChar)
    {
        if (endChar < startChar) (startChar, endChar) = (endChar, startChar);
        var rects = new List<RectF>();
        foreach (LaidOutLine line in _lines)
        {
            if (line.EndChar <= startChar || line.StartChar >= endChar) continue;
            float minX = float.MaxValue, maxX = float.MinValue;
            foreach ((ShapedChar g, float penX) in line.Glyphs)
            {
                if (g.LogicalIndex + g.Length <= startChar || g.LogicalIndex >= endChar) continue;
                minX = MathF.Min(minX, penX);
                maxX = MathF.Max(maxX, penX + g.Advance);
            }
            if (minX < maxX) rects.Add(new RectF(minX, line.TopY, maxX - minX, line.Height));
        }
        return rects;
    }

    public void Draw(byte[] rgbaBuffer, int bufW, int bufH, PointF origin, RectF clip, float opacity = 1f)
    {
        if (opacity <= 0.001f || _lines.Count == 0) return;
        foreach (LaidOutLine line in _lines)
        {
            // Shadow pass
            foreach ((ShapedChar g, float penX) in line.Glyphs)
            {
                if (g.Face is null || g.ShadowColor.A == 0) continue;
                float gx = origin.X + penX + g.ShadowOffsetX;
                float gy = origin.Y + line.BaselineY + g.ShadowOffsetY;
                Color sc = g.ShadowColor.ScaleAlpha(opacity);
                RasterizedGlyph sMask = TrueTypeGlyphRasterizer.GetOrRasterize(
                    g.Face.FontId, g.Face.Font, g.GlyphId, g.Size, g.SynthBold, g.SynthItalic,
                    FontEdging.Antialias, gx - MathF.Floor(gx), GlyphClarityAndGamma.ShouldAutoHint(g.Size), g.VarCoords, g.VarWeight);
                if (!sMask.IsEmpty)
                    TextLayoutEngine.BlitGlyphMask(rgbaBuffer, bufW, bufH, sMask, (int)MathF.Floor(gx) + sMask.BearingX, (int)MathF.Round(gy) + sMask.BearingY, sc, clip);
            }

            // Outline pass
            foreach ((ShapedChar g, float penX) in line.Glyphs)
            {
                if (g.Face is null || g.OutlineColor.A == 0 || g.OutlineWidth <= 0.25f) continue;
                float gx = origin.X + penX;
                float gy = origin.Y + line.BaselineY;
                VectorPath vp = TrueTypeGlyphOutlineDecoder.DecodeToVectorPath(
                    g.Face.Font, g.GlyphId, g.Size, gx, gy, g.SynthItalic, g.VarCoords);
                if (!vp.IsEmpty)
                {
                    var strokePaint = new Paint { Color = g.OutlineColor.ScaleAlpha(opacity), Antialias = true, IsStroke = true, StrokeWidth = g.OutlineWidth };
                    VectorPathRasterizer.RasterizePath(rgbaBuffer, bufW, bufH, vp, strokePaint, Transform2D.Identity, 1f, clip);
                }
            }

            // Main glyph pass + decorations
            foreach ((ShapedChar g, float penX) in line.Glyphs)
            {
                if (g.Face is null) continue;
                float gx = origin.X + penX;
                float gy = origin.Y + line.BaselineY;
                Color clr = g.Color.ScaleAlpha(opacity);
                if (g.CustomPaint is not null)
                {
                    VectorPath vp = TrueTypeGlyphOutlineDecoder.DecodeToVectorPath(
                        g.Face.Font, g.GlyphId, g.Size, gx, gy, g.SynthItalic, g.VarCoords);
                    if (!vp.IsEmpty)
                        VectorPathRasterizer.RasterizePath(rgbaBuffer, bufW, bufH, vp, g.CustomPaint, Transform2D.Identity, opacity, clip);
                }
                else if (!ColorFontRenderer.TryDrawColorGlyph(rgbaBuffer, bufW, bufH, g.Face.Font, g.GlyphId, g.Size, gx, gy, clr, clip))
                {
                    RasterizedGlyph mask = TrueTypeGlyphRasterizer.GetOrRasterize(
                        g.Face.FontId, g.Face.Font, g.GlyphId, g.Size, g.SynthBold, g.SynthItalic,
                        FontEdging.Antialias, gx - MathF.Floor(gx), GlyphClarityAndGamma.ShouldAutoHint(g.Size), g.VarCoords, g.VarWeight);
                    if (!mask.IsEmpty)
                    {
                        TextLayoutEngine.BlitGlyphMask(
                            rgbaBuffer, bufW, bufH, mask,
                            (int)MathF.Floor(gx) + mask.BearingX,
                            (int)MathF.Round(gy) + mask.BearingY,
                            clr, clip);
                    }
                }

                if (g.Underline && g.Advance > 0.25f)
                {
                    float ruleH = Math.Max(1f, g.Size * 0.075f);
                    RectF ul = new(gx, gy + Math.Max(1f, g.Size * 0.12f), g.Advance, ruleH);
                    SoftwareGraphicsRasterizer.FillRoundRect(rgbaBuffer, bufW, bufH, ul, 0f, clr, clr, 1f, clip);
                }

                if (g.Strikethrough && g.Advance > 0.25f)
                {
                    float ruleH = Math.Max(1f, g.Size * 0.075f);
                    RectF st = new(gx, gy - (g.Size * 0.30f), g.Advance, ruleH);
                    SoftwareGraphicsRasterizer.FillRoundRect(rgbaBuffer, bufW, bufH, st, 0f, clr, clr, 1f, clip);
                }
            }
        }
    }

    private static bool CanBreakAfter(List<ShapedChar> chars, int idx)
    {
        int cur = chars[idx].RuneValue;
        int next = idx + 1 < chars.Count ? chars[idx + 1].RuneValue : 0;
        if (cur is ' ' or '\t' or '-') return true;
        // UAX #14 東亞禁則：行首禁出現句逗閉括號，行尾禁留開括號
        bool nextProhibitedLineStart = next is '，' or '。' or '！' or '？' or '；' or '：' or '、' or '」' or '）' or ')' or ']' or '.' or ',';
        bool curProhibitedLineEnd = cur is '「' or '（' or '(' or '[';
        if (nextProhibitedLineStart || curProhibitedLineEnd) return false;
        return cur >= 0x2E80;
    }
}

/// <summary>東亞直書排版器（讀取 OpenType <c>vhea</c>/<c>vmtx</c>、套用 <c>vert</c>/<c>vrt2</c> 替換或使用字級等比例行距垂直排列、由右向左分欄）。</summary>
public static class VerticalTextLayout
{
    public static float GetVerticalAdvancePx(ParsedFont font, ushort glyphId, float fontSizePx)
    {
        GetVerticalMetricsPx(font, glyphId, fontSizePx, out float advY, out _);
        return advY;
    }

    internal static void GetVerticalMetricsPx(ParsedFont font, ushort glyphId, float fontSizePx, out float advanceY, out float topSideBearingY)
    {
        ArgumentNullException.ThrowIfNull(font);
        float scale = fontSizePx / MathF.Max(1f, font.UnitsPerEm);
        topSideBearingY = 0f;
        if (font.TryGetTableSpan("vhea", out ReadOnlySpan<byte> vhea) && vhea.Length >= 36 &&
            font.TryGetTableSpan("vmtx", out ReadOnlySpan<byte> vmtx) && vmtx.Length >= 4)
        {
            ushort numV = BinaryPrimitives.ReadUInt16BigEndian(vhea.Slice(34, 2));
            if (numV > 0)
            {
                int idx = Math.Min((int)glyphId, numV - 1);
                if ((idx * 4) + 4 <= vmtx.Length)
                {
                    ushort advUnits = BinaryPrimitives.ReadUInt16BigEndian(vmtx.Slice(idx * 4, 2));
                    short tsbUnits = glyphId < numV
                        ? BinaryPrimitives.ReadInt16BigEndian(vmtx.Slice((idx * 4) + 2, 2))
                        : ReadTrailingTopSideBearing(vmtx, numV, glyphId);
                    topSideBearingY = tsbUnits * scale;
                    if (advUnits > 0)
                    {
                        advanceY = advUnits * scale;
                        return;
                    }
                }
            }
        }
        advanceY = fontSizePx * 1.05f;
    }

    private static short ReadTrailingTopSideBearing(ReadOnlySpan<byte> vmtx, int numV, ushort glyphId)
    {
        int extraOff = (numV * 4) + ((glyphId - numV) * 2);
        return extraOff >= 0 && extraOff + 2 <= vmtx.Length
            ? BinaryPrimitives.ReadInt16BigEndian(vmtx.Slice(extraOff, 2))
            : (short)0;
    }

    public static void DrawVertical(
        byte[] rgbaBuffer,
        int bufW,
        int bufH,
        ReadOnlySpan<char> text,
        RectF bounds,
        in TextStyle style,
        float opacity = 1f,
        RectF clip = default,
        FontRegistry? registry = null)
    {
        if (text.IsEmpty || opacity <= 0.001f || style.Color.A == 0 || bounds.IsEmpty) return;
        FontRegistry reg = registry ?? FontRegistry.Default;
        if (!reg.HasAnySystemOrRegisteredFont) return;

        RectF effClip = clip.IsEmpty ? new RectF(0f, 0f, bufW, bufH) : clip;
        float fontSize = Math.Clamp(style.Size > 0f ? style.Size : 14f, 4f, 400f);
        float colWidth = fontSize * Math.Clamp(style.LineHeight > 0.5f ? style.LineHeight : 1.35f, 0.9f, 3f);
        float colX = bounds.Right - (colWidth * 0.5f) - (fontSize * 0.5f);
        float penY = bounds.Y + (fontSize * 0.9f);
        Color clr = style.Color.ScaleAlpha(opacity);

        string s = text.ToString();
        for (int i = 0; i < s.Length;)
        {
            Rune r = TextLayoutEngine.ReadRuneAtSafe(s, i, out int rLen);
            i += rLen;
            if (r.Value == '\r') continue;
            if (r.Value == '\n')
            {
                colX -= colWidth;
                penY = bounds.Y + (fontSize * 0.9f);
                if (colX < bounds.X) break;
                continue;
            }
            if (!reg.TryResolveGlyph(style.FontFamily, style.Weight, style.Italic, r.Value,
                    out RegisteredFontFace? face, out ushort gid, out bool sBold, out bool sItalic))
                continue;

            OpenTypeFeatureTable ot = face.Font.FeatureTable;
            if (ot.TrySubstituteGid("vrt2", gid, out ushort vrt2Gid))
                gid = vrt2Gid;
            else if (ot.TrySubstituteGid("vert", gid, out ushort vertGid))
                gid = vertGid;

            GetVerticalMetricsPx(face.Font, gid, fontSize, out float advY, out float tsbY);
            if (penY + (fontSize * 0.2f) > bounds.Bottom)
            {
                colX -= colWidth;
                penY = bounds.Y + (fontSize * 0.9f);
                if (colX < bounds.X) break;
            }

            float drawY = penY + tsbY;
            if (!ColorFontRenderer.TryDrawColorGlyph(rgbaBuffer, bufW, bufH, face.Font, gid, fontSize, colX, drawY, clr, effClip))
            {
                float[]? varCoords = VariableFontMetrics.ResolveWeightNormalizedCoords(face.Font, style.Weight);
                int varWeight = varCoords is { Length: > 0 } ? Math.Clamp(style.Weight, 100, 950) : 400;
                RasterizedGlyph mask = TrueTypeGlyphRasterizer.GetOrRasterize(
                    face.FontId, face.Font, gid, fontSize, sBold, sItalic,
                    FontEdging.Antialias, colX - MathF.Floor(colX), GlyphClarityAndGamma.ShouldAutoHint(fontSize), varCoords, varWeight);
                if (!mask.IsEmpty)
                {
                    TextLayoutEngine.BlitGlyphMask(
                        rgbaBuffer, bufW, bufH, mask,
                        (int)MathF.Floor(colX) + mask.BearingX,
                        (int)MathF.Round(drawY) + mask.BearingY,
                        clr, effClip);
                }
            }
            penY += advY + style.LetterSpacing;
        }
    }
}
