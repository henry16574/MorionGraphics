using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Typography;

public static partial class TextLayoutEngine
{
    private readonly record struct AsciiLineSpan(int Start, int TrimEnd, float Width);

    /// <summary>零配置 ASCII 自動換行量測快速路徑：直接以字體快取陣列計算各行範圍與寬度，完全免除字串切割與 <c>MeasuredLine</c> 配置。</summary>
    private static bool TryMeasureWrappedAsciiFast(
        ReadOnlySpan<char> text,
        in TextStyle style,
        float fontSize,
        float lineHeight,
        float maxWidth,
        FontRegistry registry,
        out SizeF result)
    {
        result = default;
        if (!CanUseAsciiWrapFastPath(text, in style, registry, out AsciiMeasureContext? ctx))
            return false;

        Span<AsciiLineSpan> lineBuf = stackalloc AsciiLineSpan[64];
        AsciiLineSpan[]? rented = null;
        try
        {
            int lineCount = ComputeAsciiWrappedLines(text, ctx!, fontSize, style.LetterSpacing, maxWidth, ref lineBuf, ref rented);
            if (lineCount < 0) return false;

            float widest = 0f;
            ReadOnlySpan<AsciiLineSpan> lines = rented is not null ? rented.AsSpan(0, lineCount) : lineBuf[..lineCount];
            for (int i = 0; i < lineCount; i++)
                widest = MathF.Max(widest, lines[i].Width);
            result = new SizeF(widest, Math.Max(1, lineCount) * lineHeight);
            return true;
        }
        finally
        {
            if (rented is not null) ArrayPool<AsciiLineSpan>.Shared.Return(rented);
        }
    }

    /// <summary>零配置 ASCII 自動換行繪製快速路徑：重用 <c>t_directGlyphScratch</c> 逐行直繪，免除字串配置與 <c>Rune</c> 解碼。</summary>
    private static bool TryDrawWrappedAsciiFast(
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
        FontRegistry registry)
    {
        if (!CanUseAsciiWrapFastPath(text, in style, registry, out AsciiMeasureContext? ctx))
            return false;

        Span<AsciiLineSpan> lineBuf = stackalloc AsciiLineSpan[64];
        AsciiLineSpan[]? rented = null;
        try
        {
            int lineCount = ComputeAsciiWrappedLines(text, ctx!, fontSize, style.LetterSpacing, bounds.Width, ref lineBuf, ref rented);
            if (lineCount <= 0) return lineCount == 0;

            ReadOnlySpan<AsciiLineSpan> lines = rented is not null ? rented.AsSpan(0, lineCount) : lineBuf[..lineCount];
            int maxLines = Math.Max(1, (int)MathF.Floor(MathF.Max(lineHeight, bounds.Height) / lineHeight));
            if (lineCount > maxLines) lineCount = maxLines;

            float baselineFromLineTop = ComputeCanonicalBaselineFromLineTop(lineHeight);
            Color mainClr = style.Color.ScaleAlpha(opacity);
            Color shadowClr = style.ShadowColor.ScaleAlpha(opacity);
            Color outlineClr = style.OutlineColor.ScaleAlpha(opacity);

            RegisteredFontFace primary = ctx!.Primary!;
            ParsedFont.AsciiMetricsCache cache = ctx.Cache!;
            ref int advRef = ref MemoryMarshal.GetArrayDataReference(cache.Advance1000);
            ref ushort gidRef = ref MemoryMarshal.GetArrayDataReference(cache.AsciiGlyphIds);
            int[]? kernRowOffsets = cache.AsciiKernRowOffsets;
            short[]? kern1000 = cache.CompactKern1000;
            bool hasAsciiKern = kernRowOffsets is not null && kern1000 is not null;
            ref int kernRowRef = ref (hasAsciiKern ? ref MemoryMarshal.GetArrayDataReference(kernRowOffsets!) : ref Unsafe.NullRef<int>());
            ref short kernRef = ref (hasAsciiKern ? ref MemoryMarshal.GetArrayDataReference(kern1000!) : ref Unsafe.NullRef<short>());
            float scale = (fontSize * ctx.FaceScale) / 1000f;
            float synthBoldAdd = ctx.SynthBold ? Math.Max(0.4f, fontSize * ctx.FaceScale * 0.03f) : 0f;
            float letterSpacing = style.LetterSpacing;
            float faceScale = ctx.FaceScale;
            bool synthBold = ctx.SynthBold;
            bool synthItalic = style.Italic && !primary.Italic;

            // Fast direct path: no shadow/outline/decoration/color font → bypass List<PositionedGlyph> and RenderLineGlyphs
            bool canDirectBlit =
                mainClr.A > 0 &&
                shadowClr.A == 0 &&
                !(outlineClr.A > 0 && style.OutlineWidth > 0.25f) &&
                !style.Underline &&
                !style.Strikethrough &&
                !primary.Font.HasColorTables;

            if (canDirectBlit)
            {
                float glyphFontSize = fontSize * faceScale;
                bool autoHint = GlyphClarityAndGamma.ShouldAutoHint(glyphFontSize);
                TrueTypeGlyphRasterizer.FastGlyphPage glyphPage = TrueTypeGlyphRasterizer.GetFastPage(
                    primary.FontId, glyphFontSize, synthBold, synthItalic, FontEdging.Antialias, autoHint);
                int clipX0 = Math.Max(0, (int)MathF.Floor(clip.X));
                int clipY0 = Math.Max(0, (int)MathF.Floor(clip.Y));
                int clipX1 = Math.Min(bufferWidth, (int)MathF.Ceiling(clip.Right));
                int clipY1 = Math.Min(bufferHeight, (int)MathF.Ceiling(clip.Bottom));
                ParsedFont font = primary.Font;

                for (int li = 0; li < lineCount; li++)
                {
                    float lineTop = bounds.Y + (li * lineHeight);
                    if (lineTop > bounds.Bottom) break;

                    AsciiLineSpan line = lines[li];
                    float startX = style.Align switch
                    {
                        TextAlign.Center => bounds.X + ((bounds.Width - line.Width) * 0.5f),
                        TextAlign.Right => bounds.Right - line.Width,
                        _ => bounds.X
                    };
                    float baselineY = lineTop + baselineFromLineTop;
                    int gyBase = (int)MathF.Round(baselineY);
                    float penX = startX;
                    int prevKernRow = -1;

                    for (int i = line.Start; i < line.TrimEnd; i++)
                    {
                        int c = text[i];
                        if (prevKernRow >= 0)
                            penX += Unsafe.Add(ref kernRef, prevKernRow | c) * scale;
                        ushort gid = Unsafe.Add(ref gidRef, c);
                        float floorX = MathF.Floor(penX);
                        byte phase = (byte)Math.Clamp((int)MathF.Floor((penX - floorX) * 4f), 0, 3);
                        RasterizedGlyph mask = glyphPage.GetOrRasterizeFast(font, gid, phase);
                        if (!mask.IsEmpty)
                        {
                            BlitGlyphMaskClipped(
                                rgbaBuffer, bufferWidth, mask, (int)floorX + mask.BearingX, gyBase + mask.BearingY,
                                mainClr, clipX0, clipY0, clipX1, clipY1);
                        }
                        penX += (Unsafe.Add(ref advRef, c) * scale) + letterSpacing + synthBoldAdd;
                        prevKernRow = hasAsciiKern ? Unsafe.Add(ref kernRowRef, c) : -1;
                    }
                }
                return true;
            }

            List<PositionedGlyph> glyphs = t_directGlyphScratch ??= new List<PositionedGlyph>(64);
            for (int li = 0; li < lineCount; li++)
            {
                float lineTop = bounds.Y + (li * lineHeight);
                if (lineTop > bounds.Bottom) break;

                AsciiLineSpan line = lines[li];
                glyphs.Clear();
                float penX = 0f;
                int prevKernRow = -1;
                for (int i = line.Start; i < line.TrimEnd; i++)
                {
                    int c = text[i];
                    if (prevKernRow >= 0)
                        penX += Unsafe.Add(ref kernRef, prevKernRow | c) * scale;
                    ushort gid = Unsafe.Add(ref gidRef, c);
                    float adv = (Unsafe.Add(ref advRef, c) * scale) + letterSpacing + synthBoldAdd;
                    glyphs.Add(new PositionedGlyph(primary, gid, penX, 0f, 0f, adv, synthBold, synthItalic, faceScale));
                    penX += adv;
                    prevKernRow = hasAsciiKern ? Unsafe.Add(ref kernRowRef, c) : -1;
                }

                float startX = style.Align switch
                {
                    TextAlign.Center => bounds.X + ((bounds.Width - line.Width) * 0.5f),
                    TextAlign.Right => bounds.Right - line.Width,
                    _ => bounds.X
                };
                RenderLineGlyphs(rgbaBuffer, bufferWidth, bufferHeight, glyphs, line.Width, fontSize,
                    startX, lineTop + baselineFromLineTop, mainClr, shadowClr, outlineClr, in style, clip);
            }
            glyphs.Clear();
            return true;
        }
        finally
        {
            if (rented is not null) ArrayPool<AsciiLineSpan>.Shared.Return(rented);
        }
    }

    private static bool CanUseAsciiWrapFastPath(
        ReadOnlySpan<char> text, in TextStyle style, FontRegistry registry, out AsciiMeasureContext? ctx)
    {
        ctx = null;
        if (style.Features != OpenTypeFeatures.None ||
            style.Direction == TextDirection.RightToLeft ||
            style.LetterSpacing < 0f)
            return false;

        char prev = '\0';
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if ((uint)(c - 0x20) >= 0x5Fu) return false;
            if (prev == 'f' && c is 'f' or 'i' or 'l') return false;
            prev = c;
        }

        ctx = GetAsciiMeasureContext(in style, registry);
        return ctx.Usable && ctx.Cache is not null && ctx.Cache.AllPrintableAsciiSafe;
    }

    private static int ComputeAsciiWrappedLines(
        ReadOnlySpan<char> text,
        AsciiMeasureContext ctx,
        float fontSize,
        float letterSpacing,
        float maxWidth,
        ref Span<AsciiLineSpan> lineBuf,
        ref AsciiLineSpan[]? rented)
    {
        ParsedFont.AsciiMetricsCache cache = ctx.Cache!;
        ref int advRef = ref MemoryMarshal.GetArrayDataReference(cache.Advance1000);
        int[]? kernRowOffsets = cache.AsciiKernRowOffsets;
        short[]? kern1000 = cache.CompactKern1000;
        bool hasAsciiKern = kernRowOffsets is not null && kern1000 is not null;
        ref int kernRowRef = ref (hasAsciiKern ? ref MemoryMarshal.GetArrayDataReference(kernRowOffsets!) : ref Unsafe.NullRef<int>());
        ref short kernRef = ref (hasAsciiKern ? ref MemoryMarshal.GetArrayDataReference(kern1000!) : ref Unsafe.NullRef<short>());

        float scale = (fontSize * ctx.FaceScale) / 1000f;
        float synthBoldAdd = ctx.SynthBold ? Math.Max(0.4f, fontSize * ctx.FaceScale * 0.03f) : 0f;
        float extraPerChar = letterSpacing + synthBoldAdd;

        int lineCount = 0;
        int start = 0;
        int len = text.Length;

        while (start < len)
        {
            int bestEnd = start;
            int lastSpaceEnd = -1;
            int lastTrimEnd = start;
            int trimEnd = start;
            float width = 0f;
            float widthBeforeWs = 0f;
            float lastTrimWidth = 0f;
            int prevKernRow = -1;

            int i = start;
            while (i < len)
            {
                int c = text[i];
                float kern = prevKernRow >= 0 ? Unsafe.Add(ref kernRef, prevKernRow | c) * scale : 0f;
                float stepW = kern + (Unsafe.Add(ref advRef, c) * scale) + extraPerChar;
                if (i > start && width + stepW > maxWidth)
                    break;

                width += stepW;
                i++;
                bestEnd = i;
                bool isWs = c == ' ';
                if (!isWs)
                {
                    trimEnd = i;
                    widthBeforeWs = width;
                }
                else
                {
                    lastSpaceEnd = i;
                    lastTrimEnd = trimEnd;
                    lastTrimWidth = widthBeforeWs;
                }
                prevKernRow = hasAsciiKern ? Unsafe.Add(ref kernRowRef, c) : -1;
            }

            int lineTrimEnd;
            float lineW;
            if (bestEnd == start)
            {
                bestEnd = start + 1;
                lineTrimEnd = text[start] == ' ' ? start : bestEnd;
                lineW = lineTrimEnd > start ? Math.Max(0f, (Unsafe.Add(ref advRef, text[start]) * scale) + synthBoldAdd) : 0f;
            }
            else if (i < len && lastSpaceEnd > start)
            {
                bestEnd = lastSpaceEnd;
                lineTrimEnd = lastTrimEnd;
                lineW = Math.Max(0f, lastTrimWidth - (lastTrimEnd > start ? letterSpacing : 0f));
            }
            else
            {
                lineTrimEnd = trimEnd;
                lineW = Math.Max(0f, widthBeforeWs - (trimEnd > start ? letterSpacing : 0f));
            }

            if (lineCount == lineBuf.Length)
            {
                int nextCap = lineBuf.Length * 2;
                AsciiLineSpan[] grown = ArrayPool<AsciiLineSpan>.Shared.Rent(nextCap);
                lineBuf.CopyTo(grown);
                if (rented is not null) ArrayPool<AsciiLineSpan>.Shared.Return(rented);
                rented = grown;
                lineBuf = rented;
            }

            lineBuf[lineCount++] = new AsciiLineSpan(start, lineTrimEnd, lineW);
            start = bestEnd;
            while (start < len && text[start] == ' ') start++;
        }

        return lineCount;
    }

    internal static void DrawTextBlobCached(
        byte[] rgbaBuffer,
        int bufW,
        int bufH,
        TextBlob blob,
        float originX,
        float originY,
        Color color,
        RectF clip,
        FontEdging edging)
    {
        if (blob.IsEmpty || color.A == 0) return;

        IReadOnlyList<TextBlobRun> runs = blob.Runs;
        int clipX0 = Math.Max(0, (int)MathF.Floor(clip.X));
        int clipY0 = Math.Max(0, (int)MathF.Floor(clip.Y));
        int clipX1 = Math.Min(bufW, (int)MathF.Ceiling(clip.Right));
        int clipY1 = Math.Min(bufH, (int)MathF.Ceiling(clip.Bottom));
        if (clipX0 >= clipX1 || clipY0 >= clipY1) return;

        for (int r = 0; r < runs.Count; r++)
        {
            TextBlobRun run = runs[r];
            RegisteredFontFace face = run.Face;
            ParsedFont font = face.Font;
            int fontId = face.FontId;
            float fontSize = run.FontSize;
            bool synthBold = run.SynthBold;
            bool synthItalic = run.SynthItalic;
            float[]? varCoords = run.NormalizedVarCoords;
            int varWeight = VariableFontMetrics.EstimateWeightFromNormalizedCoords(font, varCoords);

            bool hasColor = font.HasColorTables;
            ushort[] glyphIds = run.GlyphIds;
            PointF[] positions = run.Positions;

            for (int i = 0; i < glyphIds.Length; i++)
            {
                float pxOrigin = originX + positions[i].X;
                float pyOrigin = originY + positions[i].Y;
                ushort gid = glyphIds[i];

                if (hasColor && ColorFontRenderer.TryDrawColorGlyph(
                        rgbaBuffer, bufW, bufH, font, gid, fontSize, pxOrigin, pyOrigin, color, clip))
                {
                    continue;
                }

                float floorX = MathF.Floor(pxOrigin);
                RasterizedGlyph mask = TrueTypeGlyphRasterizer.GetOrRasterize(
                    fontId, font, gid, fontSize, synthBold, synthItalic,
                    edging, pxOrigin - floorX, GlyphClarityAndGamma.ShouldAutoHint(fontSize), varCoords, varWeight);
                if (mask.IsEmpty) continue;

                int gx = (int)floorX + mask.BearingX;
                int gy = (int)MathF.Round(pyOrigin) + mask.BearingY;
                BlitGlyphMaskClipped(rgbaBuffer, bufW, mask, gx, gy, color, clipX0, clipY0, clipX1, clipY1);
            }
        }
    }

    private static void BlitGlyphMaskClipped(
        byte[] rgbaBuffer,
        int bufW,
        RasterizedGlyph mask,
        int gx,
        int gy,
        Color color,
        int clipX0,
        int clipY0,
        int clipX1,
        int clipY1)
    {
        int x0 = Math.Max(clipX0, gx);
        int y0 = Math.Max(clipY0, gy);
        int x1 = Math.Min(clipX1, gx + mask.Width);
        int y1 = Math.Min(clipY1, gy + mask.Height);
        if (x0 >= x1 || y0 >= y1) return;

        if (mask.IsSubpixel && mask.SubpixelRgbMask is { Length: > 0 })
        {
            BlitGlyphMask(rgbaBuffer, bufW, rgbaBuffer.Length / (bufW * 4), mask, gx, gy, color,
                new RectF(clipX0, clipY0, clipX1 - clipX0, clipY1 - clipY0));
            return;
        }

        byte[] alphaMask = mask.AlphaMask;
        int maskW = mask.Width;
        if (alphaMask.Length < maskW * mask.Height) return;

        int colorR = color.R;
        int colorG = color.G;
        int colorB = color.B;
        int colorA = color.A;
        bool opaqueColor = colorA == 255;

        ref byte srcBase = ref MemoryMarshal.GetArrayDataReference(alphaMask);
        ref byte dstBase = ref MemoryMarshal.GetArrayDataReference(rgbaBuffer);

        int count = x1 - x0;
        int maskStartX = x0 - gx;
        int dstRowStride = bufW * 4;
        ref byte gammaLut = ref GlyphClarityAndGamma.GetCoverageLutRef(colorR, colorG, colorB);

        if (opaqueColor)
        {
            BlitGlyphMaskOpaqueColorSimd(
                rgbaBuffer, alphaMask, maskW, maskStartX, gx, gy, x0, y0, x1, y1,
                dstRowStride, colorR, colorG, colorB, ref gammaLut);
        }
        else
        {
            for (int py = y0; py < y1; py++)
            {
                ref byte sRow = ref Unsafe.Add(ref srcBase, (py - gy) * maskW + maskStartX);
                ref byte dRow = ref Unsafe.Add(ref dstBase, py * dstRowStride + (x0 << 2));
                for (int i = 0; i < count; i++)
                {
                    int cov = Unsafe.Add(ref sRow, i);
                    if (cov == 0) continue;
                    int gCov = Unsafe.Add(ref gammaLut, cov);
                    int prod = (colorA * gCov) + 128;
                    int sa = (prod + (prod >> 8)) >> 8;
                    if (sa == 0) continue;

                    ref byte d = ref Unsafe.Add(ref dRow, i << 2);
                    if (Unsafe.Add(ref d, 3) == 255)
                    {
                        int inv = 255 - sa;
                        int r = (colorR * sa) + (d * inv) + 128;
                        int g = (colorG * sa) + (Unsafe.Add(ref d, 1) * inv) + 128;
                        int b = (colorB * sa) + (Unsafe.Add(ref d, 2) * inv) + 128;
                        d = (byte)((r + (r >> 8)) >> 8);
                        Unsafe.Add(ref d, 1) = (byte)((g + (g >> 8)) >> 8);
                        Unsafe.Add(ref d, 2) = (byte)((b + (b >> 8)) >> 8);
                    }
                    else
                    {
                        int di = py * dstRowStride + ((x0 + i) << 2);
                        SoftwareGraphicsRasterizer.BlendPixel(rgbaBuffer, di, new Color((byte)colorR, (byte)colorG, (byte)colorB, (byte)sa));
                    }
                }
            }
        }
    }
}
