using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;
using Morion.Graphics.Vectors;

namespace Morion.Graphics.Typography;

public static partial class ColorFontRenderer
{
    private const int MaxSvgUncompressedBytes = 4 * 1024 * 1024;

    internal static bool HasSvgGlyph(ParsedFont font, ushort glyphId) =>
        TryFindSvgDocSpan(font, glyphId, out _, out _, out _);

    internal static bool TryDrawSvgGlyph(
        byte[] buffer, int bufW, int bufH, ParsedFont font, ushort glyphId,
        float fontSizePx, float originX, float baselineY, RectF clip, in Transform2D? extraTransform)
    {
        if (!TryFindSvgDocSpan(font, glyphId, out ReadOnlySpan<byte> docBytes, out ushort startGid, out ushort endGid))
            return false;

        byte[] raw = docBytes.ToArray();
        if (raw.Length >= 2 && raw[0] == 0x1F && raw[1] == 0x8B)
        {
            if (!TryDecompressGzipBounded(raw, MaxSvgUncompressedBytes, out byte[]? decompressed) || decompressed is null)
                return false;
            raw = decompressed;
        }

        string xml = Encoding.UTF8.GetString(raw);
        if (string.IsNullOrWhiteSpace(xml)) return false;
        SvgDocument doc;
        try { doc = SvgDocument.Parse(xml); }
        catch { return false; }

        SvgElementNode? rootOverride = null;
        if (startGid != endGid && doc.ElementsById.TryGetValue($"glyph{glyphId}", out SvgElementNode? targetGlyph))
        {
            var wrapper = new SvgElementNode { Tag = "svg" };
            foreach (KeyValuePair<string, string> kv in doc.Root.Attributes)
                wrapper.Attributes[kv.Key] = kv.Value;
            foreach (KeyValuePair<string, string> kv in doc.Root.InlineStyles)
            {
                if (!kv.Key.Equals("display", StringComparison.OrdinalIgnoreCase))
                    wrapper.InlineStyles[kv.Key] = kv.Value;
            }
            wrapper.Children.Add(targetGlyph);
            rootOverride = wrapper;
        }

        RectF? viewBoxOverride = null;
        if (!doc.Root.Attributes.ContainsKey("viewBox") && font.UnitsPerEm > 0)
        {
            viewBoxOverride = new RectF(0f, -font.Ascender, font.UnitsPerEm, font.UnitsPerEm);
        }

        if (rootOverride is not null || viewBoxOverride.HasValue)
        {
            doc = doc.CreateView(rootOverride, viewBoxOverride);
        }

        int px = Math.Clamp((int)MathF.Ceiling(fontSizePx * 1.25f), 8, 512);
        RgbaImage rendered = SvgDocumentRenderer.RenderToImage(doc, px, px);
        var dst = new RectF(originX, baselineY - (fontSizePx * 0.85f), fontSizePx, fontSizePx);
        var src = new RectF(0f, 0f, rendered.Width, rendered.Height);
        Matrix3x3 m = extraTransform.HasValue ? Matrix3x3.FromTransform2D(extraTransform.Value) : Matrix3x3.Identity;
        AdvancedPrimitiveRasterizer.DrawImageTransformed(buffer, bufW, bufH, rendered, dst, src, in m, SamplingOptions.LinearMipmap, null, 1f, clip, null);
        return true;
    }

    private static bool TryDecompressGzipBounded(byte[] compressed, int maxBytes, out byte[]? result)
    {
        result = null;
        try
        {
            using var srcMs = new MemoryStream(compressed);
            using var gz = new GZipStream(srcMs, CompressionMode.Decompress);
            using var outMs = new MemoryStream(Math.Min(compressed.Length * 4, maxBytes));
            byte[] chunk = ArrayPool<byte>.Shared.Rent(16384);
            try
            {
                int total = 0;
                int read;
                while ((read = gz.Read(chunk, 0, chunk.Length)) > 0)
                {
                    total += read;
                    if (total > maxBytes) return false;
                    outMs.Write(chunk, 0, read);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(chunk);
            }
            result = outMs.ToArray();
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private static bool TryFindSvgDocSpan(
        ParsedFont font, ushort glyphId, out ReadOnlySpan<byte> docBytes, out ushort startGid, out ushort endGid)
    {
        docBytes = default;
        startGid = 0;
        endGid = 0;
        if (!font.TryGetTableSpan("SVG ", out ReadOnlySpan<byte> svg) || svg.Length < 10) return false;
        uint docListOff = BinaryPrimitives.ReadUInt32BigEndian(svg.Slice(2, 4));
        if ((long)docListOff + 2L > svg.Length) return false;
        ReadOnlySpan<byte> list = svg[(int)docListOff..];
        ushort count = BinaryPrimitives.ReadUInt16BigEndian(list.Slice(0, 2));
        for (int i = 0; i < count && 2L + (((long)i + 1L) * 12L) <= list.Length; i++)
        {
            int rec = 2 + (i * 12);
            ushort sGid = BinaryPrimitives.ReadUInt16BigEndian(list.Slice(rec, 2));
            ushort eGid = BinaryPrimitives.ReadUInt16BigEndian(list.Slice(rec + 2, 2));
            if (glyphId < sGid || glyphId > eGid) continue;
            uint off = BinaryPrimitives.ReadUInt32BigEndian(list.Slice(rec + 4, 4));
            uint len = BinaryPrimitives.ReadUInt32BigEndian(list.Slice(rec + 8, 4));
            if (len > 0 && (long)off + len <= list.Length)
            {
                docBytes = list.Slice((int)off, (int)len);
                startGid = sGid;
                endGid = eGid;
                return true;
            }
        }
        return false;
    }

    internal static bool HasColrV1Glyph(ParsedFont font, ushort glyphId) =>
        TryFindColrV1RootPaint(font, glyphId, out _, out _, out _, out _);

    internal static bool TryDrawColrV1Glyph(
        byte[] buffer, int bufW, int bufH, ParsedFont font, ushort glyphId,
        float fontSizePx, float originX, float baselineY, Color fgColor, RectF clip, in Transform2D? extraTransform)
    {
        if (!TryFindColrV1RootPaint(font, glyphId, out ReadOnlySpan<byte> colr, out Color[] palette, out uint layerListOff, out int rootPaintOff))
            return false;

        Transform2D baseXf = extraTransform ?? Transform2D.Identity;
        float scale = fontSizePx / MathF.Max(1f, font.UnitsPerEm);
        EvaluateColrV1Paint(colr, layerListOff, palette, font, scale, originX, baselineY, fgColor,
            rootPaintOff, in baseXf, buffer, bufW, bufH, clip, depth: 0);
        return true;
    }

    private static bool TryFindColrV1RootPaint(
        ParsedFont font, ushort glyphId, out ReadOnlySpan<byte> colr, out Color[] palette, out uint layerListOff, out int rootPaintOff)
    {
        colr = default;
        palette = [];
        layerListOff = 0;
        rootPaintOff = 0;
        if (!font.TryGetTableSpan("COLR", out colr) || !font.TryGetTableSpan("CPAL", out ReadOnlySpan<byte> cpal) ||
            colr.Length < 34 || cpal.Length < 12)
            return false;

        if (BinaryPrimitives.ReadUInt16BigEndian(colr.Slice(0, 2)) != 1) return false;
        palette = ParseCpal(cpal);
        if (palette.Length == 0) return false;

        uint baseListOff = BinaryPrimitives.ReadUInt32BigEndian(colr.Slice(14, 4));
        layerListOff = BinaryPrimitives.ReadUInt32BigEndian(colr.Slice(18, 4));
        if (baseListOff == 0 || (long)baseListOff + 4L > colr.Length) return false;

        ReadOnlySpan<byte> baseList = colr[(int)baseListOff..];
        uint numBase = BinaryPrimitives.ReadUInt32BigEndian(baseList.Slice(0, 4));
        for (int i = 0; i < numBase && 4L + (((long)i + 1L) * 6L) <= baseList.Length; i++)
        {
            int rec = 4 + (i * 6);
            if (BinaryPrimitives.ReadUInt16BigEndian(baseList.Slice(rec, 2)) == glyphId)
            {
                uint pRel = BinaryPrimitives.ReadUInt32BigEndian(baseList.Slice(rec + 2, 4));
                long absPaint = (long)baseListOff + pRel;
                if (pRel > 0 && absPaint >= 0 && absPaint < colr.Length)
                {
                    rootPaintOff = (int)absPaint;
                    return true;
                }
            }
        }
        return false;
    }

    private static void EvaluateColrV1Paint(
        ReadOnlySpan<byte> colr, uint layerListOff, Color[] palette, ParsedFont font,
        float scale, float ox, float oy, Color fgColor, int pOff, in Transform2D xf,
        byte[] buffer, int bufW, int bufH, RectF clip, int depth)
    {
        if (depth > 16 || pOff < 0 || pOff >= colr.Length) return;
        byte format = colr[pOff];
        switch (format)
        {
            case 1: // PaintColrLayers
            {
                if (pOff + 6 > colr.Length || (long)layerListOff + 4L > colr.Length) return;
                byte numLayers = colr[pOff + 1];
                uint firstIdx = BinaryPrimitives.ReadUInt32BigEndian(colr.Slice(pOff + 2, 4));
                ReadOnlySpan<byte> layerList = colr[(int)layerListOff..];
                uint totalLayers = BinaryPrimitives.ReadUInt32BigEndian(layerList.Slice(0, 4));
                for (uint l = 0; l < numLayers && (long)firstIdx + l < totalLayers; l++)
                {
                    long offPosLong = 4L + (((long)firstIdx + l) * 4L);
                    if (offPosLong + 4L > layerList.Length) break;
                    uint childRel = BinaryPrimitives.ReadUInt32BigEndian(layerList.Slice((int)offPosLong, 4));
                    long childAbs = (long)layerListOff + childRel;
                    if (childRel > 0 && childAbs >= 0 && childAbs < colr.Length)
                    {
                        EvaluateColrV1Paint(colr, layerListOff, palette, font, scale, ox, oy, fgColor,
                            (int)childAbs, in xf, buffer, bufW, bufH, clip, depth + 1);
                    }
                }
                break;
            }
            case 2 or 3 or 4 or 5 or 6 or 7 or 8 or 9: // Leaf solid / gradient paint
            {
                if (TryBuildPaintFill(colr, palette, pOff, scale, ox, oy, fgColor, out Paint? leafPaint))
                {
                    RectF cover = xf.TryInvert(out Transform2D inv) ? inv.MapRect(clip) : clip;
                    var rectPath = new VectorPath { FillType = PathFillType.Winding };
                    rectPath.AddRect(new RectF(cover.Left - 1f, cover.Top - 1f, cover.Width + 2f, cover.Height + 2f));
                    VectorPathRasterizer.RasterizePath(buffer, bufW, bufH, rectPath, leafPaint!, in xf, 1f, clip);
                }
                break;
            }
            case 10: // PaintGlyph (glyphId + Paint subtable)
            {
                if (pOff + 6 > colr.Length) return;
                int childPaintOff = pOff + ReadOffset24(colr.Slice(pOff + 1, 3));
                ushort gid = BinaryPrimitives.ReadUInt16BigEndian(colr.Slice(pOff + 4, 2));
                VectorPath vp = TrueTypeGlyphOutlineDecoder.DecodeToVectorPath(font, gid, scale * font.UnitsPerEm, ox, oy);
                if (vp.IsEmpty) return;

                if (TryBuildPaintFill(colr, palette, childPaintOff, scale, ox, oy, fgColor, out Paint? paint))
                {
                    VectorPathRasterizer.RasterizePath(buffer, bufW, bufH, vp, paint!, in xf, 1f, clip);
                }
                else
                {
                    RenderMaskedColrChild(colr, layerListOff, palette, font, scale, ox, oy, fgColor,
                        vp, childPaintOff, in xf, buffer, bufW, bufH, clip, depth + 1);
                }
                break;
            }
            case 11: // PaintColrGlyph
            {
                if (pOff + 3 > colr.Length) return;
                ushort gid = BinaryPrimitives.ReadUInt16BigEndian(colr.Slice(pOff + 1, 2));
                if (TryFindColrV1RootPaint(font, gid, out _, out _, out uint subLayerOff, out int subRoot))
                {
                    EvaluateColrV1Paint(colr, subLayerOff, palette, font, scale, ox, oy, fgColor, subRoot, in xf, buffer, bufW, bufH, clip, depth + 1);
                }
                break;
            }
            case 12 or 13: // PaintTransform
            {
                if (pOff + 7 > colr.Length) return;
                int subOff = pOff + ReadOffset24(colr.Slice(pOff + 1, 3));
                int matOff = pOff + ReadOffset24(colr.Slice(pOff + 4, 3));
                if (matOff < 0 || matOff + 24 > colr.Length) return;
                float xx = ReadFixed16_16(colr.Slice(matOff, 4));
                float yx = ReadFixed16_16(colr.Slice(matOff + 4, 4));
                float xy = ReadFixed16_16(colr.Slice(matOff + 8, 4));
                float yy = ReadFixed16_16(colr.Slice(matOff + 12, 4));
                float dx = ReadFixed16_16(colr.Slice(matOff + 16, 4)) * scale;
                float dy = ReadFixed16_16(colr.Slice(matOff + 20, 4)) * scale;
                var originLocal = new Transform2D(xx, -yx, -xy, yy, dx, -dy);
                Transform2D screenLocal = ConjugateAroundOrigin(in originLocal, ox, oy);
                Transform2D combined = Transform2D.Multiply(in screenLocal, in xf);
                EvaluateColrV1Paint(colr, layerListOff, palette, font, scale, ox, oy, fgColor, subOff, in combined, buffer, bufW, bufH, clip, depth + 1);
                break;
            }
            case 14 or 15: // PaintTranslate
            {
                if (pOff + 8 > colr.Length) return;
                int subOff = pOff + ReadOffset24(colr.Slice(pOff + 1, 3));
                float dx = BinaryPrimitives.ReadInt16BigEndian(colr.Slice(pOff + 4, 2)) * scale;
                float dy = -BinaryPrimitives.ReadInt16BigEndian(colr.Slice(pOff + 6, 2)) * scale;
                Transform2D combined = Transform2D.Multiply(Transform2D.CreateTranslation(dx, dy), in xf);
                EvaluateColrV1Paint(colr, layerListOff, palette, font, scale, ox, oy, fgColor, subOff, in combined, buffer, bufW, bufH, clip, depth + 1);
                break;
            }
            case 16 or 17: // PaintScale
            {
                if (pOff + 8 > colr.Length) return;
                int subOff = pOff + ReadOffset24(colr.Slice(pOff + 1, 3));
                float sx = ReadF2Dot14(colr.Slice(pOff + 4, 2));
                float sy = ReadF2Dot14(colr.Slice(pOff + 6, 2));
                Transform2D combined = Transform2D.Multiply(Transform2D.CreateScale(sx, sy, ox, oy), in xf);
                EvaluateColrV1Paint(colr, layerListOff, palette, font, scale, ox, oy, fgColor, subOff, in combined, buffer, bufW, bufH, clip, depth + 1);
                break;
            }
            case 18 or 19: // PaintScaleAroundCenter
            {
                if (pOff + 12 > colr.Length) return;
                int subOff = pOff + ReadOffset24(colr.Slice(pOff + 1, 3));
                float sx = ReadF2Dot14(colr.Slice(pOff + 4, 2));
                float sy = ReadF2Dot14(colr.Slice(pOff + 6, 2));
                float cx = ox + (BinaryPrimitives.ReadInt16BigEndian(colr.Slice(pOff + 8, 2)) * scale);
                float cy = oy - (BinaryPrimitives.ReadInt16BigEndian(colr.Slice(pOff + 10, 2)) * scale);
                Transform2D combined = Transform2D.Multiply(Transform2D.CreateScale(sx, sy, cx, cy), in xf);
                EvaluateColrV1Paint(colr, layerListOff, palette, font, scale, ox, oy, fgColor, subOff, in combined, buffer, bufW, bufH, clip, depth + 1);
                break;
            }
            case 20 or 21: // PaintScaleUniform
            {
                if (pOff + 6 > colr.Length) return;
                int subOff = pOff + ReadOffset24(colr.Slice(pOff + 1, 3));
                float s = ReadF2Dot14(colr.Slice(pOff + 4, 2));
                Transform2D combined = Transform2D.Multiply(Transform2D.CreateScale(s, s, ox, oy), in xf);
                EvaluateColrV1Paint(colr, layerListOff, palette, font, scale, ox, oy, fgColor, subOff, in combined, buffer, bufW, bufH, clip, depth + 1);
                break;
            }
            case 22 or 23: // PaintScaleUniformAroundCenter
            {
                if (pOff + 10 > colr.Length) return;
                int subOff = pOff + ReadOffset24(colr.Slice(pOff + 1, 3));
                float s = ReadF2Dot14(colr.Slice(pOff + 4, 2));
                float cx = ox + (BinaryPrimitives.ReadInt16BigEndian(colr.Slice(pOff + 6, 2)) * scale);
                float cy = oy - (BinaryPrimitives.ReadInt16BigEndian(colr.Slice(pOff + 8, 2)) * scale);
                Transform2D combined = Transform2D.Multiply(Transform2D.CreateScale(s, s, cx, cy), in xf);
                EvaluateColrV1Paint(colr, layerListOff, palette, font, scale, ox, oy, fgColor, subOff, in combined, buffer, bufW, bufH, clip, depth + 1);
                break;
            }
            case 24 or 25: // PaintRotate
            {
                if (pOff + 6 > colr.Length) return;
                int subOff = pOff + ReadOffset24(colr.Slice(pOff + 1, 3));
                float deg = -ReadF2Dot14(colr.Slice(pOff + 4, 2)) * 180f;
                Transform2D combined = Transform2D.Multiply(Transform2D.CreateRotationDegrees(deg, ox, oy), in xf);
                EvaluateColrV1Paint(colr, layerListOff, palette, font, scale, ox, oy, fgColor, subOff, in combined, buffer, bufW, bufH, clip, depth + 1);
                break;
            }
            case 26 or 27: // PaintRotateAroundCenter
            {
                if (pOff + 10 > colr.Length) return;
                int subOff = pOff + ReadOffset24(colr.Slice(pOff + 1, 3));
                float deg = -ReadF2Dot14(colr.Slice(pOff + 4, 2)) * 180f;
                float cx = ox + (BinaryPrimitives.ReadInt16BigEndian(colr.Slice(pOff + 6, 2)) * scale);
                float cy = oy - (BinaryPrimitives.ReadInt16BigEndian(colr.Slice(pOff + 8, 2)) * scale);
                Transform2D combined = Transform2D.Multiply(Transform2D.CreateRotationDegrees(deg, cx, cy), in xf);
                EvaluateColrV1Paint(colr, layerListOff, palette, font, scale, ox, oy, fgColor, subOff, in combined, buffer, bufW, bufH, clip, depth + 1);
                break;
            }
            case 28 or 29: // PaintSkew
            {
                if (pOff + 8 > colr.Length) return;
                int subOff = pOff + ReadOffset24(colr.Slice(pOff + 1, 3));
                float xSkewRad = ReadF2Dot14(colr.Slice(pOff + 4, 2)) * MathF.PI;
                float ySkewRad = ReadF2Dot14(colr.Slice(pOff + 6, 2)) * MathF.PI;
                if (MathF.Abs(MathF.Cos(xSkewRad)) < 1e-4f || MathF.Abs(MathF.Cos(ySkewRad)) < 1e-4f) return;
                Transform2D combined = Transform2D.Multiply(Transform2D.CreateSkew(MathF.Tan(xSkewRad), -MathF.Tan(ySkewRad), ox, oy), in xf);
                EvaluateColrV1Paint(colr, layerListOff, palette, font, scale, ox, oy, fgColor, subOff, in combined, buffer, bufW, bufH, clip, depth + 1);
                break;
            }
            case 30 or 31: // PaintSkewAroundCenter
            {
                if (pOff + 12 > colr.Length) return;
                int subOff = pOff + ReadOffset24(colr.Slice(pOff + 1, 3));
                float xSkewRad = ReadF2Dot14(colr.Slice(pOff + 4, 2)) * MathF.PI;
                float ySkewRad = ReadF2Dot14(colr.Slice(pOff + 6, 2)) * MathF.PI;
                if (MathF.Abs(MathF.Cos(xSkewRad)) < 1e-4f || MathF.Abs(MathF.Cos(ySkewRad)) < 1e-4f) return;
                float cx = ox + (BinaryPrimitives.ReadInt16BigEndian(colr.Slice(pOff + 8, 2)) * scale);
                float cy = oy - (BinaryPrimitives.ReadInt16BigEndian(colr.Slice(pOff + 10, 2)) * scale);
                Transform2D combined = Transform2D.Multiply(Transform2D.CreateSkew(MathF.Tan(xSkewRad), -MathF.Tan(ySkewRad), cx, cy), in xf);
                EvaluateColrV1Paint(colr, layerListOff, palette, font, scale, ox, oy, fgColor, subOff, in combined, buffer, bufW, bufH, clip, depth + 1);
                break;
            }
            case 32: // PaintComposite
            {
                if (pOff + 8 > colr.Length) return;
                int srcOff = pOff + ReadOffset24(colr.Slice(pOff + 1, 3));
                BlendMode mode = MapColrCompositeMode(colr[pOff + 4]);
                int dstOff = pOff + ReadOffset24(colr.Slice(pOff + 5, 3));
                if (mode == BlendMode.SrcOver)
                {
                    EvaluateColrV1Paint(colr, layerListOff, palette, font, scale, ox, oy, fgColor, dstOff, in xf, buffer, bufW, bufH, clip, depth + 1);
                    EvaluateColrV1Paint(colr, layerListOff, palette, font, scale, ox, oy, fgColor, srcOff, in xf, buffer, bufW, bufH, clip, depth + 1);
                }
                else
                {
                    RenderCompositeColrChild(colr, layerListOff, palette, font, scale, ox, oy, fgColor,
                        dstOff, srcOff, mode, in xf, buffer, bufW, bufH, clip, depth + 1);
                }
                break;
            }
        }
    }

    private static void RenderMaskedColrChild(
        ReadOnlySpan<byte> colr, uint layerListOff, Color[] palette, ParsedFont font,
        float scale, float ox, float oy, Color fgColor, VectorPath vp, int childPaintOff,
        in Transform2D xf, byte[] buffer, int bufW, int bufH, RectF clip, int depth)
    {
        RectF mapped = xf.MapRect(vp.ComputeBounds());
        int x0 = Math.Max(0, (int)MathF.Floor(MathF.Max(clip.Left, mapped.Left)) - 1);
        int y0 = Math.Max(0, (int)MathF.Floor(MathF.Max(clip.Top, mapped.Top)) - 1);
        int x1 = Math.Min(bufW, (int)MathF.Ceiling(MathF.Min(clip.Right, mapped.Right)) + 1);
        int y1 = Math.Min(bufH, (int)MathF.Ceiling(MathF.Min(clip.Bottom, mapped.Bottom)) + 1);
        int bw = x1 - x0;
        int bh = y1 - y0;
        if (bw <= 0 || bh <= 0) return;

        int byteLen = bw * bh * 4;
        byte[] maskBuf = ArrayPool<byte>.Shared.Rent(byteLen);
        byte[] paintBuf = ArrayPool<byte>.Shared.Rent(byteLen);
        try
        {
            Array.Clear(maskBuf, 0, byteLen);
            Array.Clear(paintBuf, 0, byteLen);
            Transform2D subXf = Transform2D.Multiply(in xf, Transform2D.CreateTranslation(-x0, -y0));
            var subClip = new RectF(0f, 0f, bw, bh);
            var maskPaint = new Paint { Color = Color.White, Antialias = true };
            VectorPathRasterizer.RasterizePath(maskBuf, bw, bh, vp, maskPaint, in subXf, 1f, subClip);
            EvaluateColrV1Paint(colr, layerListOff, palette, font, scale, ox, oy, fgColor,
                childPaintOff, in subXf, paintBuf, bw, bh, subClip, depth);

            for (int row = 0; row < bh; row++)
            {
                int srcRow = row * bw * 4;
                int dstRow = ((y0 + row) * bufW + x0) * 4;
                for (int col = 0; col < bw; col++)
                {
                    int si = srcRow + (col * 4);
                    byte ma = maskBuf[si + 3];
                    byte pa = paintBuf[si + 3];
                    if (ma == 0 || pa == 0) continue;
                    byte outA = (byte)((pa * ma + 127) / 255);
                    if (outA == 0) continue;
                    var srcClr = Color.Rgba(paintBuf[si], paintBuf[si + 1], paintBuf[si + 2], outA);
                    PixelBlender.BlendRgba8888(buffer, dstRow + (col * 4), srcClr, BlendMode.SrcOver);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(maskBuf);
            ArrayPool<byte>.Shared.Return(paintBuf);
        }
    }

    private static void RenderCompositeColrChild(
        ReadOnlySpan<byte> colr, uint layerListOff, Color[] palette, ParsedFont font,
        float scale, float ox, float oy, Color fgColor, int dstOff, int srcOff, BlendMode mode,
        in Transform2D xf, byte[] buffer, int bufW, int bufH, RectF clip, int depth)
    {
        int x0 = Math.Max(0, (int)MathF.Floor(clip.Left));
        int y0 = Math.Max(0, (int)MathF.Floor(clip.Top));
        int x1 = Math.Min(bufW, (int)MathF.Ceiling(clip.Right));
        int y1 = Math.Min(bufH, (int)MathF.Ceiling(clip.Bottom));
        int bw = x1 - x0;
        int bh = y1 - y0;
        if (bw <= 0 || bh <= 0) return;

        int byteLen = bw * bh * 4;
        byte[] dstBuf = ArrayPool<byte>.Shared.Rent(byteLen);
        byte[] srcBuf = ArrayPool<byte>.Shared.Rent(byteLen);
        try
        {
            Array.Clear(dstBuf, 0, byteLen);
            Array.Clear(srcBuf, 0, byteLen);
            Transform2D subXf = Transform2D.Multiply(in xf, Transform2D.CreateTranslation(-x0, -y0));
            var subClip = new RectF(0f, 0f, bw, bh);

            EvaluateColrV1Paint(colr, layerListOff, palette, font, scale, ox, oy, fgColor,
                dstOff, in subXf, dstBuf, bw, bh, subClip, depth);
            EvaluateColrV1Paint(colr, layerListOff, palette, font, scale, ox, oy, fgColor,
                srcOff, in subXf, srcBuf, bw, bh, subClip, depth);

            for (int row = 0; row < bh; row++)
            {
                int srcRow = row * bw * 4;
                int dstRow = ((y0 + row) * bufW + x0) * 4;
                for (int col = 0; col < bw; col++)
                {
                    int si = srcRow + (col * 4);
                    if (dstBuf[si + 3] == 0 && srcBuf[si + 3] == 0) continue;
                    var srcClr = Color.Rgba(srcBuf[si], srcBuf[si + 1], srcBuf[si + 2], srcBuf[si + 3]);
                    PixelBlender.BlendRgba8888(dstBuf, si, srcClr, mode);
                    byte outA = dstBuf[si + 3];
                    if (outA == 0) continue;
                    var outClr = Color.Rgba(dstBuf[si], dstBuf[si + 1], dstBuf[si + 2], outA);
                    PixelBlender.BlendRgba8888(buffer, dstRow + (col * 4), outClr, BlendMode.SrcOver);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(dstBuf);
            ArrayPool<byte>.Shared.Return(srcBuf);
        }
    }

    private static bool TryBuildPaintFill(
        ReadOnlySpan<byte> colr, Color[] palette, int pOff, float scale, float ox, float oy, Color fgColor, out Paint? paint)
    {
        paint = null;
        if (pOff < 0 || pOff >= colr.Length) return false;
        byte fmt = colr[pOff];
        if (fmt is 2 or 3 && pOff + 5 <= colr.Length) // PaintSolid
        {
            ushort palIdx = BinaryPrimitives.ReadUInt16BigEndian(colr.Slice(pOff + 1, 2));
            float alpha = Math.Clamp(BinaryPrimitives.ReadInt16BigEndian(colr.Slice(pOff + 3, 2)) / 16384f, 0f, 1f);
            Color baseC = palIdx == 0xFFFF ? fgColor : (palIdx < palette.Length ? palette[palIdx] : fgColor);
            paint = new Paint { Color = baseC.ScaleAlpha(alpha), Antialias = true };
            return true;
        }
        if (fmt is 4 or 5 && pOff + 16 <= colr.Length) // PaintLinearGradient
        {
            int clOff = pOff + ReadOffset24(colr.Slice(pOff + 1, 3));
            float x0 = ox + (BinaryPrimitives.ReadInt16BigEndian(colr.Slice(pOff + 4, 2)) * scale);
            float y0 = oy - (BinaryPrimitives.ReadInt16BigEndian(colr.Slice(pOff + 6, 2)) * scale);
            float x1 = ox + (BinaryPrimitives.ReadInt16BigEndian(colr.Slice(pOff + 8, 2)) * scale);
            float y1 = oy - (BinaryPrimitives.ReadInt16BigEndian(colr.Slice(pOff + 10, 2)) * scale);
            float x2 = ox + (BinaryPrimitives.ReadInt16BigEndian(colr.Slice(pOff + 12, 2)) * scale);
            float y2 = oy - (BinaryPrimitives.ReadInt16BigEndian(colr.Slice(pOff + 14, 2)) * scale);

            var p0 = new PointF(x0, y0);
            var p1 = new PointF(x1, y1);
            float v2x = x2 - x0;
            float v2y = y2 - y0;
            float nx = -v2y;
            float ny = v2x;
            float nLenSq = (nx * nx) + (ny * ny);
            if (nLenSq > 1e-8f)
            {
                float t = (((x1 - x0) * nx) + ((y1 - y0) * ny)) / nLenSq;
                p1 = new PointF(x0 + (t * nx), y0 + (t * ny));
            }

            (GradientStop[] stops, TileMode extend) = ReadColorLine(colr, palette, clOff, fgColor, isVar: fmt == 5);
            paint = new Paint { Color = Color.White, Shader = Shader.CreateLinearGradient(p0, p1, stops, extend), Antialias = true };
            return true;
        }
        if (fmt is 6 or 7 && pOff + 16 <= colr.Length) // PaintRadialGradient
        {
            int clOff = pOff + ReadOffset24(colr.Slice(pOff + 1, 3));
            float x0 = ox + (BinaryPrimitives.ReadInt16BigEndian(colr.Slice(pOff + 4, 2)) * scale);
            float y0 = oy - (BinaryPrimitives.ReadInt16BigEndian(colr.Slice(pOff + 6, 2)) * scale);
            float r0 = BinaryPrimitives.ReadUInt16BigEndian(colr.Slice(pOff + 8, 2)) * scale;
            float x1 = ox + (BinaryPrimitives.ReadInt16BigEndian(colr.Slice(pOff + 10, 2)) * scale);
            float y1 = oy - (BinaryPrimitives.ReadInt16BigEndian(colr.Slice(pOff + 12, 2)) * scale);
            float r1 = BinaryPrimitives.ReadUInt16BigEndian(colr.Slice(pOff + 14, 2)) * scale;
            (GradientStop[] stops, TileMode extend) = ReadColorLine(colr, palette, clOff, fgColor, isVar: fmt == 7);
            paint = new Paint { Color = Color.White, Shader = Shader.CreateTwoPointConicalGradient(new PointF(x0, y0), r0, new PointF(x1, y1), r1, stops, extend), Antialias = true };
            return true;
        }
        if (fmt is 8 or 9 && pOff + 12 <= colr.Length) // PaintSweepGradient
        {
            int clOff = pOff + ReadOffset24(colr.Slice(pOff + 1, 3));
            float cx = ox + (BinaryPrimitives.ReadInt16BigEndian(colr.Slice(pOff + 4, 2)) * scale);
            float cy = oy - (BinaryPrimitives.ReadInt16BigEndian(colr.Slice(pOff + 6, 2)) * scale);
            float startDeg = ReadF2Dot14(colr.Slice(pOff + 8, 2)) * 180f;
            float endDeg = ReadF2Dot14(colr.Slice(pOff + 10, 2)) * 180f;
            (GradientStop[] stops, TileMode extend) = ReadColorLine(colr, palette, clOff, fgColor, isVar: fmt == 9);
            if (startDeg > endDeg)
            {
                (startDeg, endDeg) = (endDeg, startDeg);
                for (int i = 0; i < stops.Length; i++)
                    stops[i] = new GradientStop(1f - stops[i].Offset, stops[i].Color);
                Array.Sort(stops, static (a, b) => a.Offset.CompareTo(b.Offset));
            }
            Transform2D yFlip = Transform2D.CreateScale(1f, -1f, cx, cy);
            paint = new Paint
            {
                Color = Color.White,
                Shader = Shader.CreateSweepGradient(new PointF(cx, cy), stops, startDeg, endDeg, extend, yFlip),
                Antialias = true
            };
            return true;
        }
        return false;
    }

    private static (GradientStop[] Stops, TileMode Extend) ReadColorLine(
        ReadOnlySpan<byte> colr, Color[] palette, int clOff, Color fgColor, bool isVar)
    {
        if (clOff < 0 || clOff + 3 > colr.Length) return ([new(0f, fgColor), new(1f, fgColor)], TileMode.Clamp);
        TileMode extend = colr[clOff] switch { 1 => TileMode.Repeat, 2 => TileMode.Mirror, _ => TileMode.Clamp };
        ushort n = BinaryPrimitives.ReadUInt16BigEndian(colr.Slice(clOff + 1, 2));
        int stopSize = isVar ? 8 : 6;
        var stops = new List<GradientStop>(n);
        for (int i = 0; i < n && (long)clOff + 3L + (((long)i + 1L) * stopSize) <= colr.Length; i++)
        {
            int sOff = clOff + 3 + (i * stopSize);
            float pos = Math.Clamp(BinaryPrimitives.ReadInt16BigEndian(colr.Slice(sOff, 2)) / 16384f, 0f, 1f);
            ushort palIdx = BinaryPrimitives.ReadUInt16BigEndian(colr.Slice(sOff + 2, 2));
            float alpha = Math.Clamp(BinaryPrimitives.ReadInt16BigEndian(colr.Slice(sOff + 4, 2)) / 16384f, 0f, 1f);
            Color baseC = palIdx == 0xFFFF ? fgColor : (palIdx < palette.Length ? palette[palIdx] : fgColor);
            stops.Add(new GradientStop(pos, baseC.ScaleAlpha(alpha)));
        }
        if (stops.Count == 0) stops.Add(new GradientStop(0f, fgColor));
        return ([.. stops], extend);
    }

    private static BlendMode MapColrCompositeMode(byte rawMode) => rawMode switch
    {
        0 => BlendMode.Clear,
        1 => BlendMode.Src,
        2 => BlendMode.Dst,
        3 => BlendMode.SrcOver,
        4 => BlendMode.DstOver,
        5 => BlendMode.SrcIn,
        6 => BlendMode.DstIn,
        7 => BlendMode.SrcOut,
        8 => BlendMode.DstOut,
        9 => BlendMode.SrcATop,
        10 => BlendMode.DstATop,
        11 => BlendMode.Xor,
        12 => BlendMode.Plus,
        13 => BlendMode.Screen,
        14 => BlendMode.Overlay,
        15 => BlendMode.Darken,
        16 => BlendMode.Lighten,
        17 => BlendMode.ColorDodge,
        18 => BlendMode.ColorBurn,
        19 => BlendMode.HardLight,
        20 => BlendMode.SoftLight,
        21 => BlendMode.Difference,
        22 => BlendMode.Exclusion,
        23 => BlendMode.Multiply,
        24 => BlendMode.Hue,
        25 => BlendMode.Saturation,
        26 => BlendMode.Color,
        27 => BlendMode.Luminosity,
        _ => BlendMode.SrcOver
    };

    private static Transform2D ConjugateAroundOrigin(in Transform2D originLocal, float ox, float oy)
        => Transform2D.Multiply(
            Transform2D.Multiply(Transform2D.CreateTranslation(-ox, -oy), in originLocal),
            Transform2D.CreateTranslation(ox, oy));

    private static int ReadOffset24(ReadOnlySpan<byte> s) => (s[0] << 16) | (s[1] << 8) | s[2];
    private static float ReadFixed16_16(ReadOnlySpan<byte> s) => BinaryPrimitives.ReadInt32BigEndian(s) / 65536f;
    private static float ReadF2Dot14(ReadOnlySpan<byte> s) => BinaryPrimitives.ReadInt16BigEndian(s) / 16384f;
}
