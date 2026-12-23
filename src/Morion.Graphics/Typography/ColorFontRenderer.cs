using System.Buffers.Binary;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Typography;

/// <summary>純託管彩色／Emoji 字型渲染器（支援 OpenType <c>COLR</c>+<c>CPAL</c> v0/v1、<c>SVG </c>、<c>CBDT</c>/<c>CBLC</c> 與 <c>sbix</c> PNG 點陣）。</summary>
public static partial class ColorFontRenderer
{
    public static bool HasColorGlyph(ParsedFont font, ushort glyphId)
    {
        ArgumentNullException.ThrowIfNull(font);
        return HasColrV1Glyph(font, glyphId) ||
               HasSvgGlyph(font, glyphId) ||
               TryGetColrLayers(font, glyphId, out _) ||
               TryGetBitmapEmoji(font, glyphId, 64f, out _);
    }

    public static bool TryDrawColorGlyph(
        byte[] buffer,
        int bufW,
        int bufH,
        ParsedFont font,
        ushort glyphId,
        float fontSizePx,
        float originX,
        float baselineY,
        Color foregroundColor,
        RectF clip,
        in Transform2D? extraTransform = null)
    {
        ArgumentNullException.ThrowIfNull(font);

        if (TryDrawSvgGlyph(buffer, bufW, bufH, font, glyphId, fontSizePx, originX, baselineY, clip, in extraTransform))
        {
            return true;
        }

        if (TryDrawColrV1Glyph(buffer, bufW, bufH, font, glyphId, fontSizePx, originX, baselineY, foregroundColor, clip, in extraTransform))
        {
            return true;
        }

        if (TryGetColrLayers(font, glyphId, out List<(ushort LayerGid, Color LayerColor, bool UseForeground, Shader? Gradient)> layers))
        {
            Transform2D xf = extraTransform ?? Transform2D.Identity;
            foreach ((ushort layerGid, Color layerClr, bool useForeground, Shader? grad) in layers)
            {
                VectorPath vp = TrueTypeGlyphOutlineDecoder.DecodeToVectorPath(font, layerGid, fontSizePx, originX, baselineY);
                if (vp.IsEmpty) continue;
                var paint = new Paint
                {
                    Color = useForeground ? foregroundColor : layerClr,
                    Shader = grad,
                    Antialias = true
                };
                VectorPathRasterizer.RasterizePath(buffer, bufW, bufH, vp, paint, in xf, 1f, clip);
            }
            return true;
        }

        if (TryGetBitmapEmoji(font, glyphId, fontSizePx, out RgbaImage? emojiImg) && emojiImg is not null)
        {
            var dst = new RectF(originX, baselineY - (fontSizePx * 0.85f), fontSizePx, fontSizePx);
            var src = new RectF(0f, 0f, emojiImg.Width, emojiImg.Height);
            Matrix3x3 m = extraTransform.HasValue ? Matrix3x3.FromTransform2D(extraTransform.Value) : Matrix3x3.Identity;
            AdvancedPrimitiveRasterizer.DrawImageTransformed(buffer, bufW, bufH, emojiImg, dst, src, in m, SamplingOptions.LinearMipmap, null, 1f, clip, null);
            return true;
        }

        return false;
    }

    internal static bool TryGetColrLayers(
        ParsedFont font,
        ushort glyphId,
        out List<(ushort LayerGid, Color LayerColor, bool UseForeground, Shader? Gradient)> layers)
    {
        layers = [];
        if (!font.TryGetTableSpan("COLR", out ReadOnlySpan<byte> colr) ||
            !font.TryGetTableSpan("CPAL", out ReadOnlySpan<byte> cpal) ||
            colr.Length < 14 || cpal.Length < 12)
        {
            return false;
        }

        Color[] palette = ParseCpal(cpal);
        if (palette.Length == 0) return false;

        ushort numBase = BinaryPrimitives.ReadUInt16BigEndian(colr.Slice(2, 2));
        uint baseOff = BinaryPrimitives.ReadUInt32BigEndian(colr.Slice(4, 4));
        uint layerOff = BinaryPrimitives.ReadUInt32BigEndian(colr.Slice(8, 4));
        ushort numLayers = BinaryPrimitives.ReadUInt16BigEndian(colr.Slice(12, 2));

        // 搜尋 BaseGlyphRecord (6 bytes: glyphId, firstLayerIndex, numLayers)
        for (int i = 0; i < numBase; i++)
        {
            long recLong = (long)baseOff + (i * 6L);
            if (recLong < 0 || recLong + 6L > colr.Length) break;
            int rec = (int)recLong;
            if (BinaryPrimitives.ReadUInt16BigEndian(colr.Slice(rec, 2)) != glyphId) continue;

            ushort first = BinaryPrimitives.ReadUInt16BigEndian(colr.Slice(rec + 2, 2));
            ushort count = BinaryPrimitives.ReadUInt16BigEndian(colr.Slice(rec + 4, 2));
            for (int l = 0; l < count && first + l < numLayers; l++)
            {
                long lRecLong = (long)layerOff + ((long)(first + l) * 4L);
                if (lRecLong < 0 || lRecLong + 4L > colr.Length) break;
                int lRec = (int)lRecLong;
                ushort lGid = BinaryPrimitives.ReadUInt16BigEndian(colr.Slice(lRec, 2));
                ushort palIdx = BinaryPrimitives.ReadUInt16BigEndian(colr.Slice(lRec + 2, 2));
                bool useForeground = palIdx == 0xFFFF;
                Color c = useForeground ? Color.Black : (palIdx < palette.Length ? palette[palIdx] : Color.Black);
                layers.Add((lGid, c, useForeground, null));
            }
            return layers.Count > 0;
        }
        return false;
    }

    private static Color[] ParseCpal(ReadOnlySpan<byte> cpal)
    {
        if (cpal.Length < 12) return [];
        ushort numPaletteEntries = BinaryPrimitives.ReadUInt16BigEndian(cpal.Slice(2, 2));
        ushort numPalettes = BinaryPrimitives.ReadUInt16BigEndian(cpal.Slice(4, 2));
        ushort numColorRecords = BinaryPrimitives.ReadUInt16BigEndian(cpal.Slice(6, 2));
        uint firstColorOff = BinaryPrimitives.ReadUInt32BigEndian(cpal.Slice(8, 4));
        int firstIdx = (numPalettes > 0 && firstColorOff >= 14 && cpal.Length >= 14)
            ? BinaryPrimitives.ReadUInt16BigEndian(cpal.Slice(12, 2))
            : 0;

        int count = numPaletteEntries > 0 ? numPaletteEntries : numColorRecords;
        if (numColorRecords > 0 && firstIdx + count > numColorRecords)
            count = Math.Max(0, numColorRecords - firstIdx);
        if (count <= 0 || (long)firstColorOff + (((long)firstIdx + count) * 4L) > cpal.Length)
            return [];

        var colors = new Color[count];
        for (int i = 0; i < count; i++)
        {
            int o = (int)((long)firstColorOff + (((long)firstIdx + i) * 4L));
            // CPAL 儲存為 BGRA
            colors[i] = Color.Rgba(cpal[o + 2], cpal[o + 1], cpal[o], cpal[o + 3]);
        }
        return colors;
    }

    internal static bool TryGetBitmapEmoji(ParsedFont font, ushort glyphId, float desiredPx, out RgbaImage? image)
    {
        image = null;
        if (TryGetSbixBitmap(font, glyphId, desiredPx, out image)) return true;
        return TryGetCbdtBitmap(font, glyphId, desiredPx, out image);
    }

    private static bool TryGetSbixBitmap(ParsedFont font, ushort glyphId, float desiredPx, out RgbaImage? image)
    {
        image = null;
        if (!font.TryGetTableSpan("sbix", out ReadOnlySpan<byte> sbix) || sbix.Length < 12) return false;
        uint numStrikes = BinaryPrimitives.ReadUInt32BigEndian(sbix.Slice(4, 4));
        if (numStrikes == 0 || 8L + ((long)numStrikes * 4L) > sbix.Length) return false;

        int bestStrikeOff = -1;
        ushort bestPpem = 0;
        for (int i = 0; i < numStrikes; i++)
        {
            uint sOff = BinaryPrimitives.ReadUInt32BigEndian(sbix.Slice(8 + (i * 4), 4));
            if ((long)sOff + 4L > sbix.Length) continue;
            ushort ppem = BinaryPrimitives.ReadUInt16BigEndian(sbix.Slice((int)sOff, 2));
            if (bestStrikeOff < 0 || Math.Abs(ppem - desiredPx) < Math.Abs(bestPpem - desiredPx))
            {
                bestStrikeOff = (int)sOff;
                bestPpem = ppem;
            }
        }
        if (bestStrikeOff < 0) return false;

        long gOffPosLong = (long)bestStrikeOff + 4L + ((long)glyphId * 4L);
        if (gOffPosLong < 0 || gOffPosLong + 8L > sbix.Length) return false;
        int gOffPos = (int)gOffPosLong;
        uint dStart = BinaryPrimitives.ReadUInt32BigEndian(sbix.Slice(gOffPos, 4));
        uint dEnd = BinaryPrimitives.ReadUInt32BigEndian(sbix.Slice(gOffPos + 4, 4));
        long absStart = (long)bestStrikeOff + dStart;
        long absEnd = (long)bestStrikeOff + dEnd;
        if (dEnd <= dStart || dEnd - dStart <= 8 || absStart < 0 || absEnd > sbix.Length) return false;

        ReadOnlySpan<byte> rec = sbix.Slice((int)absStart, (int)(absEnd - absStart));
        if (rec.Slice(4, 4).SequenceEqual("png "u8))
        {
            return PngCodec.TryDecode(rec[8..], out image, out _);
        }
        return false;
    }

    private static bool TryGetCbdtBitmap(ParsedFont font, ushort glyphId, float desiredPx, out RgbaImage? image)
    {
        image = null;
        if (!font.TryGetTableSpan("CBLC", out ReadOnlySpan<byte> cblc) ||
            !font.TryGetTableSpan("CBDT", out ReadOnlySpan<byte> cbdt) ||
            cblc.Length < 8 || cbdt.Length < 4)
            return false;

        uint numSizes = BinaryPrimitives.ReadUInt32BigEndian(cblc.Slice(4, 4));
        int bestIdx = -1;
        byte bestPpem = 0;
        for (int i = 0; i < numSizes; i++)
        {
            long recOffLong = 8L + ((long)i * 48L);
            if (recOffLong < 0 || recOffLong + 48L > cblc.Length) break;
            byte ppemY = cblc[(int)recOffLong + 45];
            if (bestIdx < 0 || Math.Abs(ppemY - desiredPx) < Math.Abs(bestPpem - desiredPx))
            {
                bestIdx = i;
                bestPpem = ppemY;
            }
        }
        if (bestIdx < 0) return false;

        int strikeOff = 8 + (bestIdx * 48);
        uint indexSubArrOff = BinaryPrimitives.ReadUInt32BigEndian(cblc.Slice(strikeOff, 4));
        uint numSubTables = BinaryPrimitives.ReadUInt32BigEndian(cblc.Slice(strikeOff + 8, 4));

        for (int s = 0; s < numSubTables; s++)
        {
            long subHdrLong = (long)indexSubArrOff + ((long)s * 8L);
            if (subHdrLong < 0 || subHdrLong + 8L > cblc.Length) break;
            int subHdr = (int)subHdrLong;
            ushort firstGid = BinaryPrimitives.ReadUInt16BigEndian(cblc.Slice(subHdr, 2));
            ushort lastGid = BinaryPrimitives.ReadUInt16BigEndian(cblc.Slice(subHdr + 2, 2));
            if (glyphId < firstGid || glyphId > lastGid) continue;

            uint addOff = BinaryPrimitives.ReadUInt32BigEndian(cblc.Slice(subHdr + 4, 4));
            long subOffLong = (long)indexSubArrOff + addOff;
            if (subOffLong < 0 || subOffLong + 8L > cblc.Length) continue;
            int subOff = (int)subOffLong;

            ushort indexFormat = BinaryPrimitives.ReadUInt16BigEndian(cblc.Slice(subOff, 2));
            ushort imageFormat = BinaryPrimitives.ReadUInt16BigEndian(cblc.Slice(subOff + 2, 2));
            uint imgDataOff = BinaryPrimitives.ReadUInt32BigEndian(cblc.Slice(subOff + 4, 4));
            if (imageFormat is not (17 or 18 or 19)) continue;

            long gOff;
            long gNext;
            if (indexFormat == 1)
            {
                long idxPosLong = (long)subOff + 8L + ((long)(glyphId - firstGid) * 4L);
                if (idxPosLong < 0 || idxPosLong + 8L > cblc.Length) continue;
                int idxPos = (int)idxPosLong;
                gOff = (long)imgDataOff + BinaryPrimitives.ReadUInt32BigEndian(cblc.Slice(idxPos, 4));
                gNext = (long)imgDataOff + BinaryPrimitives.ReadUInt32BigEndian(cblc.Slice(idxPos + 4, 4));
            }
            else if (indexFormat == 2)
            {
                if ((long)subOff + 20L > cblc.Length) continue;
                uint imageSize = BinaryPrimitives.ReadUInt32BigEndian(cblc.Slice(subOff + 8, 4));
                if (imageSize == 0) continue;
                gOff = (long)imgDataOff + ((long)(glyphId - firstGid) * imageSize);
                gNext = gOff + imageSize;
            }
            else if (indexFormat == 3)
            {
                long idxPosLong = (long)subOff + 8L + ((long)(glyphId - firstGid) * 2L);
                if (idxPosLong < 0 || idxPosLong + 4L > cblc.Length) continue;
                int idxPos = (int)idxPosLong;
                gOff = (long)imgDataOff + BinaryPrimitives.ReadUInt16BigEndian(cblc.Slice(idxPos, 2));
                gNext = (long)imgDataOff + BinaryPrimitives.ReadUInt16BigEndian(cblc.Slice(idxPos + 2, 2));
            }
            else
            {
                continue;
            }

            int metricsSkip = imageFormat == 17 ? 5 : (imageFormat == 18 ? 8 : 0);
            if (gOff >= 0 && gNext > gOff + metricsSkip + 4L && gNext <= cbdt.Length)
            {
                uint pngLen = BinaryPrimitives.ReadUInt32BigEndian(cbdt.Slice((int)gOff + metricsSkip, 4));
                long pngStart = gOff + metricsSkip + 4L;
                if (pngLen > 0 && pngStart + pngLen <= cbdt.Length)
                {
                    return PngCodec.TryDecode(cbdt.Slice((int)pngStart, (int)pngLen), out image, out _);
                }
            }
        }
        return false;
    }
}
