using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading;

namespace Morion.Graphics.Typography;

internal sealed class FontUnitGlyphOutline
{
    public static readonly FontUnitGlyphOutline Empty = new([], []);

    public readonly Vectors.PathVerb[] Verbs;
    public readonly PointF[] Points;

    public FontUnitGlyphOutline(Vectors.PathVerb[] verbs, PointF[] points)
    {
        Verbs = verbs;
        Points = points;
    }
}

/// <summary>扁平化後之螢幕座標有向輪廓線段（Y 軸向下，供非零纏繞掃描線光柵化）。</summary>
public readonly record struct GlyphEdge(float X0, float Y0, float X1, float Y1);

internal sealed class DecodedGlyphOutline
{
    public static readonly DecodedGlyphOutline Empty = new([], 0f, 0f, 0f, 0f, null);

    public DecodedGlyphOutline(
        List<GlyphEdge> edges,
        float minX,
        float minY,
        float maxX,
        float maxY,
        List<GlyphEdge>? horizontalStems = null)
    {
        Edges = edges;
        MinX = minX;
        MinY = minY;
        MaxX = maxX;
        MaxY = maxY;
        HorizontalStems = horizontalStems;
    }

    public List<GlyphEdge> Edges { get; }
    public List<GlyphEdge>? HorizontalStems { get; }
    public float MinX { get; }
    public float MinY { get; }
    public float MaxX { get; }
    public float MaxY { get; }
    public bool IsEmpty => Edges.Count == 0;
}

/// <summary>純託管 TrueType <c>glyf</c> / <c>loca</c> 簡單與複合字形向量輪廓解碼器。</summary>
public static partial class TrueTypeGlyphOutlineDecoder
{
    private const byte FlagOnCurve = 0x01;
    private const byte FlagXShort = 0x02;
    private const byte FlagYShort = 0x04;
    private const byte FlagRepeat = 0x08;
    private const byte FlagXSameOrPos = 0x10;
    private const byte FlagYSameOrPos = 0x20;

    private const ushort CompArgsAreWords = 0x0001;
    private const ushort CompArgsAreXyValues = 0x0002;
    private const ushort CompWeHaveScale = 0x0008;
    private const ushort CompMoreComponents = 0x0020;
    private const ushort CompWeHaveXyScale = 0x0040;
    private const ushort CompWeHaveTwoByTwo = 0x0080;

    public static IReadOnlyList<GlyphEdge> DecodeEdges(
        ParsedFont font,
        ushort glyphId,
        float fontSizePx,
        bool synthItalic = false) =>
        Decode(font, glyphId, fontSizePx, synthItalic).Edges;

    public static Vectors.VectorPath DecodeToVectorPath(
        ParsedFont font,
        ushort glyphId,
        float fontSizePx,
        float offsetX = 0f,
        float offsetY = 0f,
        bool synthItalic = false,
        float[]? normalizedVarCoords = null)
    {
        ArgumentNullException.ThrowIfNull(font);
        if (fontSizePx <= 0f || glyphId >= font.NumGlyphs)
            return new Vectors.VectorPath { FillType = Vectors.PathFillType.Winding };

        if (font.IsCffOpenType)
            return CffGlyphOutlineDecoder.DecodeToVectorPath(font, glyphId, fontSizePx, offsetX, offsetY, synthItalic);

        float scale = fontSizePx / font.UnitsPerEm;

        // 靜態字型字形快取：將 glyf 原始設計單位向量輪廓快取於 ParsedFont，
        // 後續以任意字號/位移/斜體請求時直接 AVX2 縮放平移並精確配置輸出陣列。
        if (normalizedVarCoords is not { Length: > 0 })
        {
            FontUnitGlyphOutline?[] cache = font.GetOrCreateGlyphOutlineCache();
            FontUnitGlyphOutline? cached = Volatile.Read(ref cache[glyphId]);
            if (cached is null)
            {
                cached = BuildFontUnitOutline(font, glyphId);
                Volatile.Write(ref cache[glyphId], cached);
            }
            return MaterializeScaledOutline(cached, scale, offsetX, offsetY, synthItalic);
        }

        var path = new Vectors.VectorPath { FillType = Vectors.PathFillType.Winding };
        if (!font.TryGetGlyfSpan(out ReadOnlySpan<byte> glyf))
        {
            return path;
        }

        DecodeIntoPath(font, glyf, glyphId, scale, synthItalic, OutlineTransform.Identity, offsetX, offsetY, depth: 0, path, normalizedVarCoords, flipY: true);
        return path;
    }

    private static FontUnitGlyphOutline BuildFontUnitOutline(ParsedFont font, ushort glyphId)
    {
        if (!font.TryGetGlyfSpan(out ReadOnlySpan<byte> glyf))
        {
            return FontUnitGlyphOutline.Empty;
        }

        var path = new Vectors.VectorPath { FillType = Vectors.PathFillType.Winding };
        DecodeIntoPath(font, glyf, glyphId, scale: 1f, synthItalic: false, OutlineTransform.Identity, offsetX: 0f, offsetY: 0f, depth: 0, path, normalizedVarCoords: null, flipY: false);
        if (path.IsEmpty)
        {
            return FontUnitGlyphOutline.Empty;
        }

        Vectors.PathVerb[] verbs = path.VerbsSpan.ToArray();
        PointF[] points = path.PointsSpan.ToArray();
        return new FontUnitGlyphOutline(verbs, points);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Vectors.VectorPath MaterializeScaledOutline(
        FontUnitGlyphOutline tmpl,
        float scale,
        float offsetX,
        float offsetY,
        bool synthItalic)
    {
        int nVerbs = tmpl.Verbs.Length;
        int nPts = tmpl.Points.Length;
        if (nVerbs == 0 || nPts == 0)
        {
            return new Vectors.VectorPath { FillType = Vectors.PathFillType.Winding };
        }

        Vectors.PathVerb[] verbs = GC.AllocateUninitializedArray<Vectors.PathVerb>(nVerbs);
        tmpl.Verbs.AsSpan().CopyTo(verbs);

        PointF[] pts = GC.AllocateUninitializedArray<PointF>(nPts);
        ref PointF srcRef = ref MemoryMarshal.GetArrayDataReference(tmpl.Points);
        ref PointF dstRef = ref MemoryMarshal.GetArrayDataReference(pts);
        float negScale = -scale;

        if (!synthItalic)
        {
            int i = 0;
            if (Avx.IsSupported && Unsafe.SizeOf<PointF>() == 8 && nPts >= 4)
            {
                ref float srcF = ref Unsafe.As<PointF, float>(ref srcRef);
                ref float dstF = ref Unsafe.As<PointF, float>(ref dstRef);
                Vector256<float> vScale = Vector256.Create(scale, negScale, scale, negScale, scale, negScale, scale, negScale);
                Vector256<float> vOff = Vector256.Create(offsetX, offsetY, offsetX, offsetY, offsetX, offsetY, offsetX, offsetY);
                int simdEnd = nPts - 3;
                for (; i < simdEnd; i += 4)
                {
                    int fi = i << 1;
                    Vector256<float> v = Vector256.LoadUnsafe(ref Unsafe.Add(ref srcF, fi));
                    Vector256<float> res = Fma.IsSupported
                        ? Fma.MultiplyAdd(v, vScale, vOff)
                        : Avx.Add(Avx.Multiply(v, vScale), vOff);
                    res.StoreUnsafe(ref Unsafe.Add(ref dstF, fi));
                }
            }
            else if (Vector128.IsHardwareAccelerated && Unsafe.SizeOf<PointF>() == 8 && nPts >= 2)
            {
                i = ScaleOutlinePointsVector128Core(ref srcRef, ref dstRef, nPts, scale, negScale, offsetX, offsetY);
            }
            for (; i < nPts; i++)
            {
                PointF p = Unsafe.Add(ref srcRef, i);
                Unsafe.Add(ref dstRef, i) = new PointF(offsetX + (p.X * scale), offsetY + (p.Y * negScale));
            }
        }
        else
        {
            float italicFactor = scale * 0.21f;
            for (int i = 0; i < nPts; i++)
            {
                PointF p = Unsafe.Add(ref srcRef, i);
                Unsafe.Add(ref dstRef, i) = new PointF(offsetX + (p.X * scale) + (p.Y * italicFactor), offsetY + (p.Y * negScale));
            }
        }

        return new Vectors.VectorPath(verbs, pts, Vectors.PathFillType.Winding);
    }

    /// <summary>
    /// 使用跨平台 4-float <see cref="Vector128{T}"/>（每次處理 2 個 <see cref="PointF"/>）縮放與平移字形輪廓點陣列。
    /// </summary>
    internal static void ScaleOutlinePoints(ReadOnlySpan<PointF> src, Span<PointF> dst, float scale, float offsetX, float offsetY)
    {
        if (src.IsEmpty)
            return;

        if (dst.Length < src.Length)
            throw new ArgumentOutOfRangeException(nameof(dst), dst.Length, "Destination span is smaller than source span.");

        int nPts = src.Length;
        float negScale = -scale;
        ref PointF srcRef = ref MemoryMarshal.GetReference(src);
        ref PointF dstRef = ref MemoryMarshal.GetReference(dst);
        int i = 0;

        if (Avx.IsSupported && Unsafe.SizeOf<PointF>() == 8 && nPts >= 4)
        {
            ref float srcF = ref Unsafe.As<PointF, float>(ref srcRef);
            ref float dstF = ref Unsafe.As<PointF, float>(ref dstRef);
            Vector256<float> vScale = Vector256.Create(scale, negScale, scale, negScale, scale, negScale, scale, negScale);
            Vector256<float> vOff = Vector256.Create(offsetX, offsetY, offsetX, offsetY, offsetX, offsetY, offsetX, offsetY);
            int simdEnd = nPts - 3;
            for (; i < simdEnd; i += 4)
            {
                int fi = i << 1;
                Vector256<float> v = Vector256.LoadUnsafe(ref Unsafe.Add(ref srcF, fi));
                Vector256<float> res = Fma.IsSupported
                    ? Fma.MultiplyAdd(v, vScale, vOff)
                    : Avx.Add(Avx.Multiply(v, vScale), vOff);
                res.StoreUnsafe(ref Unsafe.Add(ref dstF, fi));
            }
        }
        else if (Vector128.IsHardwareAccelerated && Unsafe.SizeOf<PointF>() == 8 && nPts >= 2)
        {
            i = ScaleOutlinePointsVector128Core(ref srcRef, ref dstRef, nPts, scale, negScale, offsetX, offsetY);
        }

        for (; i < nPts; i++)
        {
            PointF p = Unsafe.Add(ref srcRef, i);
            Unsafe.Add(ref dstRef, i) = new PointF(offsetX + (p.X * scale), offsetY + (p.Y * negScale));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ScaleOutlinePointsVector128Core(
        ref PointF srcRef, ref PointF dstRef, int nPts, float scale, float negScale, float offsetX, float offsetY)
    {
        ref float srcF = ref Unsafe.As<PointF, float>(ref srcRef);
        ref float dstF = ref Unsafe.As<PointF, float>(ref dstRef);
        Vector128<float> vScale = Vector128.Create(scale, negScale, scale, negScale);
        Vector128<float> vOff = Vector128.Create(offsetX, offsetY, offsetX, offsetY);
        int i = 0;
        int simdEnd = nPts - 1;
        for (; i < simdEnd; i += 2)
        {
            int fi = i << 1;
            Vector128<float> v = Vector128.LoadUnsafe(ref Unsafe.Add(ref srcF, fi));
            Vector128.MultiplyAddEstimate(v, vScale, vOff).StoreUnsafe(ref Unsafe.Add(ref dstF, fi));
        }
        return i;
    }

    /// <summary>
    /// 將字串透過 <c>cmap</c> 查詢字形 ID、計算字距與步進並將所有字形輪廓合併至單一 <see cref="Vectors.VectorPath"/>（對標 <c>SKFont.GetTextPath</c>）。
    /// </summary>
    public static Vectors.VectorPath DecodeTextToVectorPath(
        ParsedFont font,
        ReadOnlySpan<char> text,
        float fontSizePx,
        float offsetX = 0f,
        float offsetY = 0f,
        bool synthItalic = false)
    {
        var path = new Vectors.VectorPath { FillType = Vectors.PathFillType.Winding };
        DecodeTextIntoVectorPath(font, text, fontSizePx, path, offsetX, offsetY, synthItalic);
        return path;
    }

    /// <summary>零中間路徑配置版本：直接將字串各字形輪廓附加至既有的 <paramref name="destination"/>。</summary>
    public static void DecodeTextIntoVectorPath(
        ParsedFont font,
        ReadOnlySpan<char> text,
        float fontSizePx,
        Vectors.VectorPath destination,
        float offsetX = 0f,
        float offsetY = 0f,
        bool synthItalic = false)
    {
        ArgumentNullException.ThrowIfNull(font);
        ArgumentNullException.ThrowIfNull(destination);
        if (text.IsEmpty || fontSizePx <= 0f) return;

        if (font.IsCffOpenType)
        {
            float penCff = offsetX;
            float advScaleCff = fontSizePx / 1000f;
            ushort prevCff = 0;
            bool hasPrevCff = false;
            foreach (System.Text.Rune r in text.EnumerateRunes())
            {
                if (!font.TryGetGlyphId(r.Value, out ushort gid)) continue;
                if (hasPrevCff) penCff += (font.GetKerningAdjustment1000(prevCff, gid) * advScaleCff);
                Vectors.VectorPath gp = CffGlyphOutlineDecoder.DecodeToVectorPath(font, gid, fontSizePx, penCff, offsetY, synthItalic);
                if (!gp.IsEmpty) AppendVectorPath(destination, gp);
                penCff += font.GetAdvanceWidth1000(gid) * advScaleCff;
                prevCff = gid;
                hasPrevCff = true;
            }
            return;
        }

        float scale = fontSizePx / font.UnitsPerEm;
        float advScale = fontSizePx / 1000f;
        float penX = offsetX;
        ushort prevGid = 0;
        bool hasPrev = false;
        FontUnitGlyphOutline?[] cache = font.GetOrCreateGlyphOutlineCache();

        foreach (System.Text.Rune r in text.EnumerateRunes())
        {
            if (!font.TryGetGlyphId(r.Value, out ushort gid)) continue;
            if (hasPrev) penX += font.GetKerningAdjustment1000(prevGid, gid) * advScale;
            if (gid < font.NumGlyphs)
            {
                FontUnitGlyphOutline? cached = Volatile.Read(ref cache[gid]);
                if (cached is null)
                {
                    cached = BuildFontUnitOutline(font, gid);
                    Volatile.Write(ref cache[gid], cached);
                }
                if (cached.Verbs.Length > 0 && cached.Points.Length > 0)
                {
                    AppendScaledOutline(destination, cached, scale, penX, offsetY, synthItalic);
                }
            }
            penX += font.GetAdvanceWidth1000(gid) * advScale;
            prevGid = gid;
            hasPrev = true;
        }
    }

    private static void AppendScaledOutline(
        Vectors.VectorPath dst,
        FontUnitGlyphOutline tmpl,
        float scale,
        float offsetX,
        float offsetY,
        bool synthItalic)
    {
        float negScale = -scale;
        float italicFactor = scale * 0.21f;
        ReadOnlySpan<Vectors.PathVerb> verbs = tmpl.Verbs;
        ReadOnlySpan<PointF> pts = tmpl.Points;
        int pi = 0;
        for (int vi = 0; vi < verbs.Length; vi++)
        {
            switch (verbs[vi])
            {
                case Vectors.PathVerb.MoveTo:
                {
                    PointF p = pts[pi++];
                    float x = offsetX + (p.X * scale) + (synthItalic ? p.Y * italicFactor : 0f);
                    dst.MoveTo(x, offsetY + (p.Y * negScale));
                    break;
                }
                case Vectors.PathVerb.LineTo:
                {
                    PointF p = pts[pi++];
                    float x = offsetX + (p.X * scale) + (synthItalic ? p.Y * italicFactor : 0f);
                    dst.LineTo(x, offsetY + (p.Y * negScale));
                    break;
                }
                case Vectors.PathVerb.QuadTo:
                {
                    PointF c = pts[pi++];
                    PointF e = pts[pi++];
                    float cx = offsetX + (c.X * scale) + (synthItalic ? c.Y * italicFactor : 0f);
                    float ex = offsetX + (e.X * scale) + (synthItalic ? e.Y * italicFactor : 0f);
                    dst.QuadTo(cx, offsetY + (c.Y * negScale), ex, offsetY + (e.Y * negScale));
                    break;
                }
                case Vectors.PathVerb.CubicTo:
                {
                    PointF c1 = pts[pi++];
                    PointF c2 = pts[pi++];
                    PointF e = pts[pi++];
                    float c1x = offsetX + (c1.X * scale) + (synthItalic ? c1.Y * italicFactor : 0f);
                    float c2x = offsetX + (c2.X * scale) + (synthItalic ? c2.Y * italicFactor : 0f);
                    float ex = offsetX + (e.X * scale) + (synthItalic ? e.Y * italicFactor : 0f);
                    dst.CubicTo(c1x, offsetY + (c1.Y * negScale), c2x, offsetY + (c2.Y * negScale), ex, offsetY + (e.Y * negScale));
                    break;
                }
                case Vectors.PathVerb.Close:
                    dst.Close();
                    break;
            }
        }
    }

    private static void AppendVectorPath(Vectors.VectorPath dst, Vectors.VectorPath src)
    {
        ReadOnlySpan<Vectors.PathVerb> verbs = src.VerbsSpan;
        ReadOnlySpan<PointF> pts = src.PointsSpan;
        int pi = 0;
        for (int vi = 0; vi < verbs.Length; vi++)
        {
            switch (verbs[vi])
            {
                case Vectors.PathVerb.MoveTo: dst.MoveTo(pts[pi++]); break;
                case Vectors.PathVerb.LineTo: dst.LineTo(pts[pi++]); break;
                case Vectors.PathVerb.QuadTo: dst.QuadTo(pts[pi], pts[pi + 1]); pi += 2; break;
                case Vectors.PathVerb.CubicTo: dst.CubicTo(pts[pi], pts[pi + 1], pts[pi + 2]); pi += 3; break;
                case Vectors.PathVerb.Close: dst.Close(); break;
            }
        }
    }

    private static void DecodeIntoPath(
        ParsedFont font,
        ReadOnlySpan<byte> glyf,
        ushort glyphId,
        float scale,
        bool synthItalic,
        in OutlineTransform xf,
        float offsetX,
        float offsetY,
        int depth,
        Vectors.VectorPath path,
        float[]? normalizedVarCoords,
        bool flipY)
    {
        if (depth > 8 || glyphId >= font.NumGlyphs || glyphId + 1 >= font.LocaOffsets.Length) return;
        int start = font.LocaOffsets[glyphId], end = font.LocaOffsets[glyphId + 1];
        if (end <= start || end - start < 10 || end > glyf.Length) return;

        ReadOnlySpan<byte> g = glyf.Slice(start, end - start);
        short contourCount = BinaryPrimitives.ReadInt16BigEndian(g.Slice(0, 2));
        if (contourCount > 0)
        {
            int headerBytes = 10 + (contourCount * 2);
            if (g.Length < headerBytes + 2) return;

            ushort[]? rentedEndPts = null;
            Span<ushort> endPts = contourCount <= 32
                ? stackalloc ushort[contourCount]
                : (rentedEndPts = ArrayPool<ushort>.Shared.Rent(contourCount)).AsSpan(0, contourCount);

            byte[]? rentedFlags = null;
            short[]? rentedXs = null;
            short[]? rentedYs = null;
            PointF[]? rentedPts = null;
            try
            {
                for (int i = 0; i < contourCount; i++)
                {
                    endPts[i] = BinaryPrimitives.ReadUInt16BigEndian(g.Slice(10 + (i * 2), 2));
                }

                int totalPts = endPts[contourCount - 1] + 1;
                ushort instrLen = BinaryPrimitives.ReadUInt16BigEndian(g.Slice(headerBytes, 2));
                int pos = headerBytes + 2 + instrLen;
                if (pos >= g.Length || totalPts <= 0 || totalPts > 16384) return;

                Span<byte> flags = totalPts <= 256
                    ? stackalloc byte[totalPts]
                    : (rentedFlags = ArrayPool<byte>.Shared.Rent(totalPts)).AsSpan(0, totalPts);
                Span<short> xs = totalPts <= 256
                    ? stackalloc short[totalPts]
                    : (rentedXs = ArrayPool<short>.Shared.Rent(totalPts)).AsSpan(0, totalPts);
                Span<short> ys = totalPts <= 256
                    ? stackalloc short[totalPts]
                    : (rentedYs = ArrayPool<short>.Shared.Rent(totalPts)).AsSpan(0, totalPts);
                Span<PointF> mappedPts = totalPts <= 256
                    ? stackalloc PointF[totalPts]
                    : (rentedPts = ArrayPool<PointF>.Shared.Rent(totalPts)).AsSpan(0, totalPts);

                int flagIdx = 0;
                while (flagIdx < totalPts && pos < g.Length)
                {
                    byte fl = g[pos++];
                    flags[flagIdx++] = fl;
                    if ((fl & FlagRepeat) != 0 && pos < g.Length)
                    {
                        byte rep = g[pos++];
                        int stop = Math.Min(totalPts, flagIdx + rep);
                        flags.Slice(flagIdx, stop - flagIdx).Fill(fl);
                        flagIdx = stop;
                    }
                }
                if (flagIdx < totalPts)
                {
                    flags.Slice(flagIdx).Clear();
                }

                ReadCoordsInto(g, ref pos, flags, FlagXShort, FlagXSameOrPos, xs);
                ReadCoordsInto(g, ref pos, flags, FlagYShort, FlagYSameOrPos, ys);

                if (normalizedVarCoords is { Length: > 0 })
                {
                    short[] varXs = xs.ToArray();
                    short[] varYs = ys.ToArray();
                    VariableFontSupport.ApplyGlyphVariationDeltas(font, glyphId, normalizedVarCoords, varXs, varYs, endPts);
                    varXs.AsSpan().CopyTo(xs);
                    varYs.AsSpan().CopyTo(ys);
                }

                float yScale = flipY ? -scale : scale;
                if (xf.IsIdentity && !synthItalic)
                {
                    if (!flipY && scale == 1f && offsetX == 0f && offsetY == 0f)
                    {
                        for (int i = 0; i < totalPts; i++)
                        {
                            mappedPts[i] = new PointF(xs[i], ys[i]);
                        }
                    }
                    else
                    {
                        for (int i = 0; i < totalPts; i++)
                        {
                            mappedPts[i] = new PointF(offsetX + (xs[i] * scale), offsetY + (ys[i] * yScale));
                        }
                    }
                }
                else
                {
                    float italicFactor = synthItalic ? scale * 0.21f : 0f;
                    for (int i = 0; i < totalPts; i++)
                    {
                        PointF t = xf.Apply(xs[i], ys[i]);
                        float sx = offsetX + (t.X * scale) + (t.Y * italicFactor);
                        float sy = offsetY + (t.Y * yScale);
                        mappedPts[i] = new PointF(sx, sy);
                    }
                }

                path.EnsureCapacity(
                    path.VerbCount + totalPts + (contourCount * 2),
                    path.PointCount + totalPts + (totalPts >> 1) + (contourCount * 2));

                int cStart = 0;
                for (int c = 0; c < contourCount; c++)
                {
                    int cEnd = endPts[c];
                    int len = cEnd - cStart + 1;
                    if (len >= 2 && cEnd < totalPts)
                    {
                        ReadOnlySpan<PointF> cPts = mappedPts.Slice(cStart, len);
                        ReadOnlySpan<byte> cFlags = flags.Slice(cStart, len);

                        PointF startPt;
                        int startIdx;
                        if ((cFlags[0] & FlagOnCurve) != 0)
                        {
                            startPt = cPts[0];
                            startIdx = 1;
                        }
                        else if ((cFlags[len - 1] & FlagOnCurve) != 0)
                        {
                            startPt = cPts[len - 1];
                            startIdx = 0;
                        }
                        else
                        {
                            PointF l = cPts[len - 1];
                            PointF f = cPts[0];
                            startPt = new PointF((l.X + f.X) * 0.5f, (l.Y + f.Y) * 0.5f);
                            startIdx = 0;
                        }

                        path.MoveTo(startPt);
                        int proc = 0;
                        int idx = startIdx == len ? 0 : startIdx;
                        while (proc < len)
                        {
                            PointF pt = cPts[idx];
                            if ((cFlags[idx] & FlagOnCurve) != 0)
                            {
                                path.LineTo(pt);
                                proc++;
                                if (++idx == len) idx = 0;
                            }
                            else
                            {
                                int nextIdx = idx + 1;
                                if (nextIdx == len) nextIdx = 0;
                                PointF next = cPts[nextIdx];
                                if ((cFlags[nextIdx] & FlagOnCurve) != 0)
                                {
                                    path.QuadTo(pt, next);
                                    proc += 2;
                                    idx = nextIdx + 1;
                                    if (idx == len) idx = 0;
                                }
                                else
                                {
                                    path.QuadTo(pt, new PointF((pt.X + next.X) * 0.5f, (pt.Y + next.Y) * 0.5f));
                                    proc++;
                                    idx = nextIdx;
                                }
                            }
                        }
                        path.Close();
                    }
                    cStart = cEnd + 1;
                }
            }
            finally
            {
                if (rentedEndPts is not null) ArrayPool<ushort>.Shared.Return(rentedEndPts);
                if (rentedFlags is not null) ArrayPool<byte>.Shared.Return(rentedFlags);
                if (rentedXs is not null) ArrayPool<short>.Shared.Return(rentedXs);
                if (rentedYs is not null) ArrayPool<short>.Shared.Return(rentedYs);
                if (rentedPts is not null) ArrayPool<PointF>.Shared.Return(rentedPts);
            }
        }
        else if (contourCount < 0)
        {
            List<(ushort SubGid, OutlineTransform ChildXf)> components =
                ReadCompositeComponents(font, glyf, glyphId, g[10..], normalizedVarCoords, depth);
            for (int i = 0; i < components.Count; i++)
            {
                OutlineTransform combined = OutlineTransform.Combine(in xf, components[i].ChildXf);
                DecodeIntoPath(font, glyf, components[i].SubGid, scale, synthItalic, in combined, offsetX, offsetY, depth + 1, path, normalizedVarCoords, flipY);
            }
        }
    }

    internal static DecodedGlyphOutline Decode(
        ParsedFont font,
        ushort glyphId,
        float fontSizePx,
        bool synthItalic = false,
        float[]? normalizedVarCoords = null)
    {
        ArgumentNullException.ThrowIfNull(font);
        if (fontSizePx <= 0f || glyphId >= font.NumGlyphs)
            return DecodedGlyphOutline.Empty;

        List<GlyphEdge> edges;
        List<GlyphEdge> horizontalStems;
        if (font.IsCffOpenType)
        {
            (edges, horizontalStems) = CffGlyphOutlineDecoder.DecodeEdgesWithStems(font, glyphId, fontSizePx, synthItalic);
        }
        else
        {
            if (!font.TryGetGlyfSpan(out ReadOnlySpan<byte> glyf))
                return DecodedGlyphOutline.Empty;

            float scale = fontSizePx / font.UnitsPerEm;
            edges = new List<GlyphEdge>(64);
            horizontalStems = new List<GlyphEdge>(16);
            DecodeInto(font, glyf, glyphId, scale, synthItalic, OutlineTransform.Identity, depth: 0, edges, horizontalStems, normalizedVarCoords);
        }

        if (edges.Count == 0) return DecodedGlyphOutline.Empty;

        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
        for (int i = 0; i < edges.Count; i++)
        {
            GlyphEdge e = edges[i];
            minX = MathF.Min(minX, MathF.Min(e.X0, e.X1));
            minY = MathF.Min(minY, MathF.Min(e.Y0, e.Y1));
            maxX = MathF.Max(maxX, MathF.Max(e.X0, e.X1));
            maxY = MathF.Max(maxY, MathF.Max(e.Y0, e.Y1));
        }

        return new DecodedGlyphOutline(edges, minX, minY, maxX, maxY, horizontalStems);
    }
}
